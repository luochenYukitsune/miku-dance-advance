// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Text;
using Yukiori.Core;
using Yukiori.Formats.Gltf;
using Yukiori.Formats.Vrm;

namespace Yukiori.Formats.Rights;

/// <summary>
/// Offline, read-only, pure-CPU extractor for embedded asset metadata, comments, VRM license fields,
/// and companion Readme text. Leaves caller streams open and degrades malformed or over-budget input
/// into structured warnings without throwing format exceptions.
/// </summary>
public static class AssetRightsMetadataReader
{
    private const int BinaryProbeBytes = 8 * 1024;
    private const int BinaryProbeChars = 4 * 1024;
    private const int PmdFixedHeaderBytes = 283;
    private const int VmdMaxElementCount = 2_000_000;
    private const int VrmHeaderMaxJsonDepth = 64;

    private static readonly AssetRightsReadOptions DefaultOptions = new();

    private static readonly Encoding Utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf8Lossy = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly Encoding Utf16LeStrict = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf16LeLossy = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false);
    private static readonly Encoding Utf16BeStrict = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf16BeLossy = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: false);
    private static readonly Encoding Cp932Strict = LegacyAnsiEncoding.Create(932);
    private static readonly Encoding Cp936Strict = LegacyAnsiEncoding.Create(936);
    private static readonly Encoding Cp932Lossy = CreateLossyCodePage(932);
    private static readonly Encoding Cp936Lossy = CreateLossyCodePage(936);

    /// <summary>
    /// Fast-reads only the PMX 2.0/2.1 header and the four model info strings (name, English name,
    /// comment, English comment), stopping immediately before the vertex section without touching geometry.
    /// </summary>
    public static AssetRightsRawMetadata ReadPmxHeader(Stream stream, AssetRightsReadOptions? options = null)
    {
        ValidateReadableStream(stream);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        var warnings = new List<AssetRightsParseWarning>();
        var fragments = new List<RawRightsTextFragment>();

        if (resolved.MaxHeaderBytes < 9)
        {
            warnings.Add(new(AssetRightsWarningCodes.HeaderBudgetExceeded, "Configured header byte budget is smaller than the PMX header prefix."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        Span<byte> magic = stackalloc byte[4];
        if (!TryReadExactly(stream, magic))
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, "PMX stream ended before completing the 4-byte signature."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        if (magic[0] != (byte)'P' || magic[1] != (byte)'M' || magic[2] != (byte)'X' || magic[3] != (byte)' ')
        {
            warnings.Add(new(AssetRightsWarningCodes.InvalidSignature, "Expected the four-byte PMX signature 'PMX '."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        Span<byte> versionAndSize = stackalloc byte[5];
        if (!TryReadExactly(stream, versionAndSize))
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, "PMX stream ended before completing version and header data size."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        float version = BinaryPrimitives.ReadSingleLittleEndian(versionAndSize[..4]);
        AssetSourceFormat format;
        string formatVersion;
        if (float.IsFinite(version) && MathF.Abs(version - 2.0f) <= 1e-5f)
        {
            format = AssetSourceFormat.Pmx20;
            formatVersion = "2.0";
        }
        else if (float.IsFinite(version) && MathF.Abs(version - 2.1f) <= 1e-5f)
        {
            format = AssetSourceFormat.Pmx21;
            formatVersion = "2.1";
        }
        else
        {
            warnings.Add(new(AssetRightsWarningCodes.UnsupportedVersion, "Unsupported PMX version; expected 2.0 or 2.1."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        int headerDataSize = versionAndSize[4];
        if (headerDataSize < 8)
        {
            warnings.Add(new(AssetRightsWarningCodes.InvalidHeaderDataSize, $"PMX header data size {headerDataSize} is smaller than the required 8 bytes."));
            return new AssetRightsRawMetadata { Format = format, FormatVersion = formatVersion, ParseWarnings = warnings };
        }

        long bytesConsumed = 9;
        if (headerDataSize > resolved.MaxHeaderBytes - bytesConsumed)
        {
            warnings.Add(new(AssetRightsWarningCodes.HeaderBudgetExceeded, "PMX global settings exceed configured MaxHeaderBytes."));
            return new AssetRightsRawMetadata { Format = format, FormatVersion = formatVersion, ParseWarnings = warnings };
        }

        byte[] globals = new byte[headerDataSize];
        if (!TryReadExactly(stream, globals))
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, "PMX stream ended before completing global header settings."));
            return new AssetRightsRawMetadata { Format = format, FormatVersion = formatVersion, ParseWarnings = warnings };
        }
        bytesConsumed += headerDataSize;

        PmxTextEncoding textEncoding;
        string encodingName;
        switch (globals[0])
        {
            case 0:
                textEncoding = PmxTextEncoding.Utf16LittleEndian;
                encodingName = "UTF-16LE";
                break;
            case 1:
                textEncoding = PmxTextEncoding.Utf8;
                encodingName = "UTF-8";
                break;
            default:
                warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, $"Unknown PMX text encoding flag {globals[0]}; expected 0 (UTF-16LE) or 1 (UTF-8)."));
                return new AssetRightsRawMetadata { Format = format, FormatVersion = formatVersion, ParseWarnings = warnings };
        }

        string name = string.Empty;
        string englishName = string.Empty;
        string comment = string.Empty;
        string englishComment = string.Empty;
        bool commentTruncated = false;
        bool englishCommentTruncated = false;

        if (TryReadPmxString(stream, textEncoding, "pmx.name", resolved, ref bytesConsumed, warnings, out string rawName, out _))
        {
            name = rawName;
            if (TryReadPmxString(stream, textEncoding, "pmx.englishName", resolved, ref bytesConsumed, warnings, out string rawEnglishName, out _))
            {
                englishName = rawEnglishName;
                if (TryReadPmxString(stream, textEncoding, "pmx.comment", resolved, ref bytesConsumed, warnings, out string rawComment, out commentTruncated))
                {
                    comment = rawComment;
                    if (TryReadPmxString(stream, textEncoding, "pmx.englishComment", resolved, ref bytesConsumed, warnings, out string rawEnglishComment, out englishCommentTruncated))
                    {
                        englishComment = rawEnglishComment;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(comment))
            fragments.Add(new("pmx.comment", comment, encodingName, commentTruncated));
        if (!string.IsNullOrWhiteSpace(englishComment))
            fragments.Add(new("pmx.englishComment", englishComment, encodingName, englishCommentTruncated));

        return new AssetRightsRawMetadata
        {
            Format = format,
            FormatVersion = formatVersion,
            PrimaryName = name,
            SecondaryName = englishName,
            PrimaryComment = comment,
            SecondaryComment = englishComment,
            DetectedEncoding = encodingName,
            HasEmbeddedRightsText = fragments.Count > 0,
            TextFragments = fragments,
            ParseWarnings = warnings,
        };
    }

    /// <summary>Extracts rights metadata and optional material memos from an in-memory <see cref="PmxModel"/>.</summary>
    public static AssetRightsRawMetadata FromPmxModel(PmxModel model, bool includeMaterialMemos)
        => FromPmxModel(model, new AssetRightsReadOptions { IncludeMaterialMemos = includeMaterialMemos });

    /// <summary>Extracts rights metadata and optional material memos from an in-memory <see cref="PmxModel"/>.</summary>
    public static AssetRightsRawMetadata FromPmxModel(PmxModel model, AssetRightsReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        var warnings = new List<AssetRightsParseWarning>();
        var fragments = new List<RawRightsTextFragment>();

        AssetSourceFormat format = model.Header.IsVersion21 ? AssetSourceFormat.Pmx21 : AssetSourceFormat.Pmx20;
        string formatVersion = model.Header.IsVersion21 ? "2.1" : "2.0";
        string encodingName = model.Header.TextEncoding == PmxTextEncoding.Utf16LittleEndian ? "UTF-16LE" : "UTF-8";

        string comment = TruncateText(model.Comment ?? string.Empty, resolved.MaxExtractedChars, warnings, "pmx.comment", out bool commentTruncated);
        string englishComment = TruncateText(model.EnglishComment ?? string.Empty, resolved.MaxExtractedChars, warnings, "pmx.englishComment", out bool englishCommentTruncated);

        if (!string.IsNullOrWhiteSpace(comment))
            fragments.Add(new("pmx.comment", comment, encodingName, commentTruncated));
        if (!string.IsNullOrWhiteSpace(englishComment))
            fragments.Add(new("pmx.englishComment", englishComment, encodingName, englishCommentTruncated));

        if (resolved.IncludeMaterialMemos)
        {
            int collectedMemos = 0;
            for (int i = 0; i < model.Materials.Count; i++)
            {
                string memo = model.Materials[i].Memo ?? string.Empty;
                if (string.IsNullOrWhiteSpace(memo))
                    continue;

                if (collectedMemos >= resolved.MaxMaterialMemos)
                {
                    warnings.Add(new(AssetRightsWarningCodes.MaterialMemosTruncated, $"Material memo extraction reached the configured limit of {resolved.MaxMaterialMemos}."));
                    break;
                }

                string field = $"pmx.material[{i}].memo";
                string boundedMemo = TruncateText(memo, resolved.MaxExtractedChars, warnings, field, out bool memoTruncated);
                fragments.Add(new(field, boundedMemo, encodingName, memoTruncated));
                collectedMemos++;
            }
        }

        return new AssetRightsRawMetadata
        {
            Format = format,
            FormatVersion = formatVersion,
            PrimaryName = model.Name ?? string.Empty,
            SecondaryName = model.EnglishName ?? string.Empty,
            PrimaryComment = comment,
            SecondaryComment = englishComment,
            DetectedEncoding = encodingName,
            HasEmbeddedRightsText = fragments.Count > 0,
            TextFragments = fragments,
            ParseWarnings = warnings,
        };
    }

    /// <summary>
    /// Reads PMD 1.0 fixed header metadata (CP932 name and 256-byte comment), and optionally scans the
    /// PMD English extension when the stream is seekable and within <see cref="AssetRightsReadOptions.MaxHeaderBytes"/>.
    /// </summary>
    public static AssetRightsRawMetadata ReadPmdHeader(Stream stream, AssetRightsReadOptions? options = null)
    {
        ValidateReadableStream(stream);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        var warnings = new List<AssetRightsParseWarning>();
        var fragments = new List<RawRightsTextFragment>();

        if (resolved.MaxHeaderBytes < PmdFixedHeaderBytes)
        {
            warnings.Add(new(AssetRightsWarningCodes.HeaderBudgetExceeded, "Configured MaxHeaderBytes is smaller than the 283-byte PMD header."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        long startPosition = stream.CanSeek ? stream.Position : -1;
        Span<byte> magic = stackalloc byte[3];
        if (!TryReadExactly(stream, magic))
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, "PMD stream ended before completing the 3-byte signature."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        if (magic[0] != (byte)'P' || magic[1] != (byte)'m' || magic[2] != (byte)'d')
        {
            warnings.Add(new(AssetRightsWarningCodes.InvalidSignature, "Expected the three-byte PMD signature 'Pmd'."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        byte[] headerTail = new byte[PmdFixedHeaderBytes - 3];
        if (!TryReadExactly(stream, headerTail))
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, "PMD stream ended before completing the 283-byte header."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        float version = BinaryPrimitives.ReadSingleLittleEndian(headerTail.AsSpan(0, 4));
        if (!float.IsFinite(version) || MathF.Abs(version - 1.0f) > 1e-5f)
        {
            warnings.Add(new(AssetRightsWarningCodes.UnsupportedVersion, "Unsupported PMD version; expected 1.0."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        string name = DecodeFixedAnsiField(headerTail.AsSpan(4, 20), 932, "pmd.name", warnings);
        string rawComment = DecodeFixedAnsiField(headerTail.AsSpan(24, 256), 932, "pmd.comment", warnings);
        string comment = TruncateText(rawComment, resolved.MaxExtractedChars, warnings, "pmd.comment", out bool commentTruncated);
        string englishName = string.Empty;
        string englishComment = string.Empty;
        bool englishCommentTruncated = false;

        if (!stream.CanSeek)
        {
            warnings.Add(new(AssetRightsWarningCodes.EnglishExtensionNotScanned, "Non-seekable PMD stream; only the 283-byte header was read."));
        }
        else
        {
            long availableBytes = stream.Length - startPosition;
            if (availableBytes > PmdFixedHeaderBytes)
            {
                if (!resolved.ScanPmdEnglishExtension)
                {
                    warnings.Add(new(AssetRightsWarningCodes.EnglishExtensionNotScanned, "PMD English extension scanning is disabled in options."));
                }
                else if (availableBytes > resolved.MaxHeaderBytes)
                {
                    warnings.Add(new(AssetRightsWarningCodes.EnglishExtensionNotScanned, "PMD stream size exceeds MaxHeaderBytes; only the 283-byte header was read."));
                }
                else
                {
                    try
                    {
                        stream.Position = startPosition;
                        PmdModel pmd = PmdReader.Read(stream);
                        if (pmd.HasEnglishExtension)
                        {
                            englishName = pmd.EnglishName ?? string.Empty;
                            englishComment = TruncateText(pmd.EnglishComment ?? string.Empty, resolved.MaxExtractedChars, warnings, "pmd.englishComment", out englishCommentTruncated);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException)
                    {
                        stream.Position = startPosition + PmdFixedHeaderBytes;
                        warnings.Add(new(AssetRightsWarningCodes.EnglishExtensionNotScanned, "PMD body could not be parsed for the optional English extension; kept 283-byte header."));
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(comment))
            fragments.Add(new("pmd.comment", comment, "CP932", commentTruncated));
        if (!string.IsNullOrWhiteSpace(englishComment))
            fragments.Add(new("pmd.englishComment", englishComment, "CP932", englishCommentTruncated));

        return new AssetRightsRawMetadata
        {
            Format = AssetSourceFormat.Pmd10,
            FormatVersion = "1.0",
            PrimaryName = name,
            SecondaryName = englishName,
            PrimaryComment = comment,
            SecondaryComment = englishComment,
            DetectedEncoding = "CP932",
            AnsiCodePage = 932,
            HasEmbeddedRightsText = fragments.Count > 0,
            TextFragments = fragments,
            ParseWarnings = warnings,
        };
    }

    /// <summary>Extracts rights metadata directly from an in-memory <see cref="PmdModel"/>.</summary>
    public static AssetRightsRawMetadata FromPmdModel(PmdModel model, AssetRightsReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        var warnings = new List<AssetRightsParseWarning>();
        var fragments = new List<RawRightsTextFragment>();

        string comment = TruncateText(model.Comment ?? string.Empty, resolved.MaxExtractedChars, warnings, "pmd.comment", out bool commentTruncated);
        string englishName = model.HasEnglishExtension || !string.IsNullOrEmpty(model.EnglishName) ? model.EnglishName ?? string.Empty : string.Empty;
        string rawEnglishComment = model.HasEnglishExtension || !string.IsNullOrEmpty(model.EnglishComment) ? model.EnglishComment ?? string.Empty : string.Empty;
        string englishComment = TruncateText(rawEnglishComment, resolved.MaxExtractedChars, warnings, "pmd.englishComment", out bool englishCommentTruncated);

        if (!string.IsNullOrWhiteSpace(comment))
            fragments.Add(new("pmd.comment", comment, "CP932", commentTruncated));
        if (!string.IsNullOrWhiteSpace(englishComment))
            fragments.Add(new("pmd.englishComment", englishComment, "CP932", englishCommentTruncated));

        return new AssetRightsRawMetadata
        {
            Format = AssetSourceFormat.Pmd10,
            FormatVersion = "1.0",
            PrimaryName = model.Name ?? string.Empty,
            SecondaryName = englishName,
            PrimaryComment = comment,
            SecondaryComment = englishComment,
            DetectedEncoding = "CP932",
            AnsiCodePage = 932,
            HasEmbeddedRightsText = fragments.Count > 0,
            TextFragments = fragments,
            ParseWarnings = warnings,
        };
    }

    /// <summary>
    /// Reads VMD 0001/0002 header model name and track counts. VMD contains no embedded rights text,
    /// so <see cref="AssetRightsRawMetadata.HasEmbeddedRightsText"/> is always <see langword="false"/>.
    /// </summary>
    public static AssetRightsRawMetadata ReadVmdHeader(Stream stream, AssetRightsReadOptions? options = null)
    {
        ValidateReadableStream(stream);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        var warnings = new List<AssetRightsParseWarning>();

        if (resolved.MaxHeaderBytes < 40)
        {
            warnings.Add(new(AssetRightsWarningCodes.HeaderBudgetExceeded, "Configured MaxHeaderBytes is smaller than the minimum VMD header."));
            return new AssetRightsRawMetadata { HasEmbeddedRightsText = false, ParseWarnings = warnings };
        }

        Span<byte> signature = stackalloc byte[30];
        if (!TryReadExactly(stream, signature))
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, "VMD stream ended before completing the 30-byte signature."));
            return new AssetRightsRawMetadata { HasEmbeddedRightsText = false, ParseWarnings = warnings };
        }

        int sigNul = signature.IndexOf((byte)0);
        ReadOnlySpan<byte> versionBytes = sigNul < 0 ? signature : signature[..sigNul];

        AssetSourceFormat format;
        string formatVersion;
        int modelNameWidth;
        if (versionBytes.SequenceEqual("Vocaloid Motion Data 0002"u8))
        {
            format = AssetSourceFormat.Vmd0002;
            formatVersion = "0002";
            modelNameWidth = 20;
        }
        else if (versionBytes.SequenceEqual("Vocaloid Motion Data file"u8))
        {
            format = AssetSourceFormat.Vmd0001;
            formatVersion = "0001";
            modelNameWidth = 10;
        }
        else
        {
            warnings.Add(new(AssetRightsWarningCodes.InvalidSignature, "Expected VMD signature 'Vocaloid Motion Data 0002' or 'Vocaloid Motion Data file'."));
            return new AssetRightsRawMetadata { HasEmbeddedRightsText = false, ParseWarnings = warnings };
        }

        if (30 + modelNameWidth > resolved.MaxHeaderBytes)
        {
            warnings.Add(new(AssetRightsWarningCodes.HeaderBudgetExceeded, "VMD header exceeds configured MaxHeaderBytes."));
            return new AssetRightsRawMetadata { Format = format, FormatVersion = formatVersion, HasEmbeddedRightsText = false, ParseWarnings = warnings };
        }

        Span<byte> nameBuffer = stackalloc byte[modelNameWidth];
        if (!TryReadExactly(stream, nameBuffer))
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, "VMD stream ended before completing the target model name."));
            return new AssetRightsRawMetadata { Format = format, FormatVersion = formatVersion, HasEmbeddedRightsText = false, ParseWarnings = warnings };
        }

        string modelName = DecodeVmdModelName(nameBuffer, resolved.DefaultAnsiCodePage, warnings, out int usedCodePage);
        long nonSeekSkipBudget = resolved.MaxHeaderBytes - (30 + modelNameWidth);

        int boneCount = 0;
        int morphCount = 0;
        int cameraCount = 0;
        int lightCount = 0;
        int shadowCount = 0;
        int ikCount = 0;

        if (TryReadAndSkipVmdSection(stream, stride: 111, sectionName: "bones", ref nonSeekSkipBudget, warnings, out boneCount)
            && TryReadAndSkipVmdSection(stream, stride: 23, sectionName: "morphs", ref nonSeekSkipBudget, warnings, out morphCount)
            && TryReadAndSkipVmdSection(stream, stride: 61, sectionName: "cameras", ref nonSeekSkipBudget, warnings, out cameraCount)
            && TryReadAndSkipVmdSection(stream, stride: 28, sectionName: "lights", ref nonSeekSkipBudget, warnings, out lightCount)
            && TryReadAndSkipVmdSection(stream, stride: 9, sectionName: "shadows", ref nonSeekSkipBudget, warnings, out shadowCount))
        {
            TryReadVmdTailCount(stream, minimumRecordBytes: 9, sectionName: "ik", warnings, out ikCount);
        }

        return new AssetRightsRawMetadata
        {
            Format = format,
            FormatVersion = formatVersion,
            PrimaryName = modelName,
            DetectedEncoding = $"CP{usedCodePage}",
            AnsiCodePage = usedCodePage,
            HasEmbeddedRightsText = false,
            VmdTracks = new VmdTrackProfile(boneCount, morphCount, cameraCount, lightCount, shadowCount, ikCount),
            ParseWarnings = warnings,
        };
    }

    /// <summary>Extracts target model name and track profile from an in-memory <see cref="VmdMotion"/>.</summary>
    public static AssetRightsRawMetadata FromVmdMotion(VmdMotion motion, AssetRightsReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(motion);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        int codePage = motion.OriginalModelName?.AnsiCodePage ?? resolved.DefaultAnsiCodePage;

        return new AssetRightsRawMetadata
        {
            Format = AssetSourceFormat.Vmd0002,
            FormatVersion = "0002",
            PrimaryName = motion.ModelName ?? string.Empty,
            DetectedEncoding = $"CP{codePage}",
            AnsiCodePage = codePage,
            HasEmbeddedRightsText = false,
            VmdTracks = new VmdTrackProfile(
                motion.BoneKeyframes.Count,
                motion.MorphKeyframes.Count,
                motion.CameraKeyframes.Count,
                motion.LightKeyframes.Count,
                motion.SelfShadowKeyframes.Count,
                motion.IkKeyframes.Count),
        };
    }

    /// <summary>
    /// Reads a VPD pose text stream, preserving all <c>//</c> line and trailing comments while stripping
    /// any directory prefix from <c>ParentFileName</c> so only the base file name is retained.
    /// </summary>
    public static AssetRightsRawMetadata ReadVpd(Stream stream, AssetRightsReadOptions? options = null)
    {
        ValidateReadableStream(stream);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        var warnings = new List<AssetRightsParseWarning>();
        var fragments = new List<RawRightsTextFragment>();

        byte[] bytes = ReadBoundedBytes(stream, resolved.MaxTextBytes, out bool exceededBudget);
        if (exceededBudget)
            warnings.Add(new(AssetRightsWarningCodes.TextBudgetExceeded, $"VPD stream exceeded configured MaxTextBytes ({resolved.MaxTextBytes}); truncated for inspection."));

        if (bytes.Length == 0)
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, "VPD stream is empty."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        if (ContainsNullByte(bytes.AsSpan(0, Math.Min(bytes.Length, BinaryProbeBytes))))
        {
            warnings.Add(new(AssetRightsWarningCodes.BinaryFileSkipped, "VPD input contains NUL bytes and appears to be binary."));
            return new AssetRightsRawMetadata { ParseWarnings = warnings };
        }

        string text = DecodeVpdText(bytes, resolved.VpdEncoding, exceededBudget, warnings, out string detectedEncoding, out int? ansiCodePage);

        using var reader = new StringReader(text);
        string? firstLine = reader.ReadLine();
        if (firstLine is null)
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, "VPD stream contains no lines."));
            return new AssetRightsRawMetadata { DetectedEncoding = detectedEncoding, AnsiCodePage = ansiCodePage, ParseWarnings = warnings };
        }

        var comments = new List<string>();
        var seenComments = new HashSet<string>(StringComparer.Ordinal);

        string headerBeforeComment = SplitVpdComment(firstLine, out string? firstComment);
        if (!string.Equals(headerBeforeComment.Trim(), "Vocaloid Pose Data file", StringComparison.Ordinal))
        {
            warnings.Add(new(AssetRightsWarningCodes.InvalidSignature, "Expected VPD header 'Vocaloid Pose Data file'."));
            return new AssetRightsRawMetadata
            {
                DetectedEncoding = detectedEncoding,
                AnsiCodePage = ansiCodePage,
                ParseWarnings = warnings,
            };
        }

        TryAddVpdComment(firstComment, comments, seenComments);

        string parentBaseName = string.Empty;
        bool parentParsed = false;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string statementPart = SplitVpdComment(line, out string? inlineComment);
            TryAddVpdComment(inlineComment, comments, seenComments);

            if (!parentParsed && !string.IsNullOrWhiteSpace(statementPart))
            {
                parentParsed = true;
                string trimmed = statementPart.Trim();
                int semi = trimmed.IndexOf(';');
                string rawParent = semi >= 0 ? trimmed[..semi].Trim() : trimmed;
                parentBaseName = ExtractSafeBaseFileName(rawParent);
            }
        }

        string joinedComments = comments.Count > 0 ? string.Join("\n", comments) : string.Empty;
        string boundedComments = TruncateText(joinedComments, resolved.MaxExtractedChars, warnings, "vpd.comments", out bool commentsTruncated);
        if (!string.IsNullOrWhiteSpace(boundedComments))
            fragments.Add(new("vpd.comments", boundedComments, detectedEncoding, commentsTruncated));

        return new AssetRightsRawMetadata
        {
            Format = AssetSourceFormat.Vpd,
            FormatVersion = "1.0",
            PrimaryName = parentBaseName,
            PrimaryComment = boundedComments,
            DetectedEncoding = detectedEncoding,
            AnsiCodePage = ansiCodePage,
            HasEmbeddedRightsText = fragments.Count > 0,
            TextFragments = fragments,
            ParseWarnings = warnings,
        };
    }

    /// <summary>
    /// Reads VRM 0.x (<c>extensions.VRM.meta</c>), VRM 1.0 (<c>extensions.VRMC_vrm.meta</c>), and glTF 2.0
    /// <c>asset</c> metadata via the shared <see cref="VrmMetadataReader.TryReadHeaderMetadata(Stream, int, int)"/>
    /// and <see cref="GltfReader.TryReadJsonChunk(Stream, int)"/> single source of truth. For GLB inputs, only
    /// Chunk 0 (<c>JSON</c>) is read and the trailing <c>BIN</c> geometry buffer is never read.
    /// </summary>
    public static AssetRightsRawMetadata ReadVrm(Stream stream, AssetRightsReadOptions? options = null)
    {
        ValidateReadableStream(stream);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        VrmHeaderMetadataResult header = VrmMetadataReader.TryReadHeaderMetadata(
            stream,
            maxJsonBytes: resolved.MaxHeaderBytes,
            maxJsonDepth: VrmHeaderMaxJsonDepth);
        return FromVrmHeaderMetadata(header, resolved);
    }

    /// <summary>
    /// Converts a <see cref="VrmHeaderMetadataResult"/> already produced by
    /// <see cref="VrmMetadataReader.TryReadHeaderMetadata(Stream, int, int)"/> into an <see cref="AssetRightsRawMetadata"/>.
    /// </summary>
    public static AssetRightsRawMetadata FromVrmHeaderMetadata(
        VrmHeaderMetadataResult header,
        AssetRightsReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(header);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        var warnings = new List<AssetRightsParseWarning>();
        var fragments = new List<RawRightsTextFragment>();

        if (!header.IsSuccess)
        {
            (string warningCode, string fallbackMessage, string? detectedEncoding) = header.Status switch
            {
                GltfJsonChunkReadStatus.Empty => (AssetRightsWarningCodes.TruncatedData, "VRM/glTF stream is empty.", null),
                GltfJsonChunkReadStatus.InvalidSignature => (AssetRightsWarningCodes.InvalidSignature, "Expected GLB ('glTF') binary container or glTF JSON object.", null),
                GltfJsonChunkReadStatus.UnsupportedVersion => (AssetRightsWarningCodes.UnsupportedVersion, "Unsupported GLB version; expected 2.", null),
                GltfJsonChunkReadStatus.TruncatedData => (AssetRightsWarningCodes.TruncatedData, "VRM/glTF stream ended before completing header or JSON chunk.", null),
                GltfJsonChunkReadStatus.BudgetExceeded => (AssetRightsWarningCodes.HeaderBudgetExceeded, $"VRM/glTF JSON input exceeds configured MaxHeaderBytes ({resolved.MaxHeaderBytes}).", null),
                GltfJsonChunkReadStatus.MalformedJson => (AssetRightsWarningCodes.MalformedJson, "VRM/glTF JSON payload is malformed or exceeds nesting depth limits.", "UTF-8"),
                _ => (AssetRightsWarningCodes.MalformedJson, "Unable to read VRM/glTF header metadata.", null),
            };

            warnings.Add(new(warningCode, header.ErrorMessage ?? fallbackMessage));
            return new AssetRightsRawMetadata
            {
                DetectedEncoding = detectedEncoding,
                ParseWarnings = warnings,
            };
        }

        VrmRawMetadata vrmMetadata = VrmRawMetadata.FromHeaderMetadata(header);
        AssetSourceFormat format;
        string? formatVersion;

        switch (header.SpecVersion)
        {
            case VrmSpecVersion.Vrm1:
                format = AssetSourceFormat.Vrm10;
                formatVersion = vrmMetadata.RawSpecVersion ?? "1.0";
                if (header.HasConflictingVrmExtensions)
                    warnings.Add(new(AssetRightsWarningCodes.ConflictingVrmExtensions, "GLB/glTF document declares both VRMC_vrm (1.0) and VRM (0.x) extensions; extracted VRMC_vrm metadata."));
                if (vrmMetadata.UnknownMetaFieldCount > 0)
                    warnings.Add(new(AssetRightsWarningCodes.UnknownVrmExtensionFields, $"Skipped {vrmMetadata.UnknownMetaFieldCount} unrecognized field(s) in VRMC_vrm.meta."));
                break;

            case VrmSpecVersion.Vrm0:
                format = AssetSourceFormat.Vrm0x;
                formatVersion = vrmMetadata.RawSpecVersion ?? "0.x";
                if (vrmMetadata.UnknownMetaFieldCount > 0)
                    warnings.Add(new(AssetRightsWarningCodes.UnknownVrmExtensionFields, $"Skipped {vrmMetadata.UnknownMetaFieldCount} unrecognized field(s) in VRM.meta."));
                break;

            default:
                format = AssetSourceFormat.Gltf20;
                formatVersion = vrmMetadata.GltfAssetVersion ?? "2.0";
                warnings.Add(new(
                    AssetRightsWarningCodes.NoVrmExtension,
                    header.HasExtensionsObject
                        ? "GLB/glTF document does not declare a VRMC_vrm or VRM extension; extracted glTF asset fields only."
                        : "GLB/glTF document contains no extensions object; extracted glTF asset fields only."));
                break;
        }

        AddBoundedFragment(fragments, "vrm.copyrightInformation", vrmMetadata.CopyrightInformation, "UTF-8", resolved.MaxExtractedChars, warnings);
        AddBoundedFragment(fragments, "vrm.thirdPartyLicenses", vrmMetadata.ThirdPartyLicenses, "UTF-8", resolved.MaxExtractedChars, warnings);
        AddBoundedFragment(fragments, "vrm.contactInformation", vrmMetadata.ContactInformation, "UTF-8", resolved.MaxExtractedChars, warnings);
        AddBoundedFragment(fragments, "gltf.asset.copyright", vrmMetadata.GltfAssetCopyright, "UTF-8", resolved.MaxExtractedChars, warnings);

        string primaryComment = fragments.Count > 0 ? fragments[0].Text : string.Empty;

        return new AssetRightsRawMetadata
        {
            Format = format,
            FormatVersion = formatVersion,
            PrimaryName = vrmMetadata.Name ?? vrmMetadata.Title ?? string.Empty,
            PrimaryComment = primaryComment,
            DetectedEncoding = "UTF-8",
            HasEmbeddedRightsText = header.HasVrmMetaObject || fragments.Count > 0,
            TextFragments = fragments,
            VrmMetadata = vrmMetadata,
            ParseWarnings = warnings,
        };
    }

    /// <summary>
    /// Decodes a companion Readme text stream with binary-file NUL protection and deterministic encoding
    /// fallback (UTF-8 BOM -> UTF-16LE/BE BOM -> strict UTF-8 -> CP932 -> CP936), flagging CP932/CP936
    /// ambiguity for human review.
    /// </summary>
    public static AssetRightsRawMetadata ReadCompanionReadme(Stream stream, AssetRightsReadOptions? options = null)
    {
        ValidateReadableStream(stream);
        AssetRightsReadOptions resolved = ResolveOptions(options);
        var warnings = new List<AssetRightsParseWarning>();
        var fragments = new List<RawRightsTextFragment>();

        byte[] bytes = ReadBoundedBytes(stream, resolved.MaxTextBytes, out bool exceededBudget);
        if (exceededBudget)
            warnings.Add(new(AssetRightsWarningCodes.TextBudgetExceeded, $"Readme stream exceeded configured MaxTextBytes ({resolved.MaxTextBytes}); truncated for inspection."));

        if (bytes.Length == 0)
        {
            return new AssetRightsRawMetadata
            {
                Format = AssetSourceFormat.CompanionReadme,
                DetectedEncoding = "UTF-8",
                HasEmbeddedRightsText = false,
                ParseWarnings = warnings,
            };
        }

        if (!TryDecodeCompanionReadme(bytes, resolved.DefaultAnsiCodePage, exceededBudget, warnings, out string decoded, out string detectedEncoding, out int? ansiCodePage))
        {
            return new AssetRightsRawMetadata
            {
                Format = AssetSourceFormat.CompanionReadme,
                HasEmbeddedRightsText = false,
                ParseWarnings = warnings,
            };
        }

        string boundedText = TruncateText(decoded, resolved.MaxExtractedChars, warnings, "readme.body", out bool isTruncated);
        if (!string.IsNullOrWhiteSpace(boundedText))
            fragments.Add(new("readme.body", boundedText, detectedEncoding, isTruncated));

        return new AssetRightsRawMetadata
        {
            Format = AssetSourceFormat.CompanionReadme,
            PrimaryComment = boundedText,
            DetectedEncoding = detectedEncoding,
            AnsiCodePage = ansiCodePage,
            HasEmbeddedRightsText = fragments.Count > 0,
            TextFragments = fragments,
            ParseWarnings = warnings,
        };
    }

    private static bool TryReadPmxString(
        Stream stream,
        PmxTextEncoding encoding,
        string fieldName,
        AssetRightsReadOptions options,
        ref long bytesConsumed,
        List<AssetRightsParseWarning> warnings,
        out string value,
        out bool truncated)
    {
        value = string.Empty;
        truncated = false;

        if (options.MaxHeaderBytes - bytesConsumed < 4)
        {
            warnings.Add(new(AssetRightsWarningCodes.HeaderBudgetExceeded, $"PMX field '{fieldName}' length prefix exceeds MaxHeaderBytes."));
            return false;
        }

        Span<byte> lenBytes = stackalloc byte[4];
        if (!TryReadExactly(stream, lenBytes))
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"PMX stream ended before reading '{fieldName}' byte length."));
            return false;
        }
        bytesConsumed += 4;

        int byteLength = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
        if (byteLength < 0)
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"PMX field '{fieldName}' declared a negative byte length ({byteLength})."));
            return false;
        }

        if (byteLength > options.MaxHeaderBytes - bytesConsumed)
        {
            warnings.Add(new(AssetRightsWarningCodes.HeaderBudgetExceeded, $"PMX field '{fieldName}' ({byteLength} bytes) exceeds MaxHeaderBytes."));
            return false;
        }

        if (byteLength == 0)
            return true;

        byte[] payload = new byte[byteLength];
        if (!TryReadExactly(stream, payload))
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"PMX stream ended while reading '{fieldName}'."));
            return false;
        }
        bytesConsumed += byteLength;

        string decoded;
        if (encoding == PmxTextEncoding.Utf16LittleEndian)
        {
            if ((byteLength & 1) != 0)
            {
                warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, $"PMX UTF-16LE field '{fieldName}' has odd byte length {byteLength}."));
                decoded = Utf16LeLossy.GetString(payload, 0, byteLength - 1);
            }
            else
            {
                try
                {
                    decoded = Utf16LeStrict.GetString(payload);
                }
                catch (DecoderFallbackException)
                {
                    warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, $"PMX field '{fieldName}' contains invalid UTF-16LE bytes; decoded with replacement characters."));
                    decoded = Utf16LeLossy.GetString(payload);
                }
            }
        }
        else
        {
            try
            {
                decoded = Utf8Strict.GetString(payload);
            }
            catch (DecoderFallbackException)
            {
                warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, $"PMX field '{fieldName}' contains invalid UTF-8 bytes; decoded with replacement characters."));
                decoded = Utf8Lossy.GetString(payload);
            }
        }

        value = TruncateText(decoded, options.MaxExtractedChars, warnings, fieldName, out truncated);
        return true;
    }

    private static string DecodeFixedAnsiField(ReadOnlySpan<byte> fieldBytes, int codePage, string fieldName, List<AssetRightsParseWarning> warnings)
    {
        int nul = fieldBytes.IndexOf((byte)0);
        ReadOnlySpan<byte> payload = nul < 0 ? fieldBytes : fieldBytes[..nul];
        if (payload.IsEmpty)
            return string.Empty;

        Encoding strict = codePage == 936 ? Cp936Strict : Cp932Strict;
        try
        {
            return strict.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, $"Field '{fieldName}' contains invalid CP{codePage} bytes; decoded with replacement characters."));
            Encoding lossy = codePage == 936 ? Cp936Lossy : Cp932Lossy;
            return lossy.GetString(payload);
        }
    }

    private static string DecodeVmdModelName(ReadOnlySpan<byte> fieldBytes, int preferredCodePage, List<AssetRightsParseWarning> warnings, out int usedCodePage)
    {
        usedCodePage = preferredCodePage;
        int nul = fieldBytes.IndexOf((byte)0);
        ReadOnlySpan<byte> payload = nul < 0 ? fieldBytes : fieldBytes[..nul];
        if (payload.IsEmpty)
            return string.Empty;

        Encoding primary = preferredCodePage == 936 ? Cp936Strict : Cp932Strict;
        if (TryDecodeSpan(primary, payload, out string decoded))
            return decoded;

        int alternateCodePage = preferredCodePage == 936 ? 932 : 936;
        Encoding alternate = alternateCodePage == 936 ? Cp936Strict : Cp932Strict;
        if (TryDecodeSpan(alternate, payload, out decoded))
        {
            usedCodePage = alternateCodePage;
            warnings.Add(new(AssetRightsWarningCodes.EncodingFallbackUsed, $"VMD model name failed CP{preferredCodePage} decoding; fell back to CP{alternateCodePage}."));
            return decoded;
        }

        warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, $"VMD model name failed CP{preferredCodePage} and CP{alternateCodePage} decoding; decoded with replacement characters."));
        Encoding lossy = preferredCodePage == 936 ? Cp936Lossy : Cp932Lossy;
        return lossy.GetString(payload);
    }

    private static bool TryReadAndSkipVmdSection(
        Stream stream,
        int stride,
        string sectionName,
        ref long nonSeekSkipBudget,
        List<AssetRightsParseWarning> warnings,
        out int count)
    {
        count = 0;
        Span<byte> countBytes = stackalloc byte[4];
        int read = ReadUpTo(stream, countBytes);
        if (read == 0)
            return false;
        if (read < 4)
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"VMD section '{sectionName}' count was truncated."));
            return false;
        }

        uint rawCount = BinaryPrimitives.ReadUInt32LittleEndian(countBytes);
        if (rawCount > VmdMaxElementCount)
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"VMD section '{sectionName}' count ({rawCount}) exceeds safety limit."));
            return false;
        }

        long payloadBytes = (long)rawCount * stride;
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (payloadBytes > remaining)
            {
                warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"VMD section '{sectionName}' declares {rawCount} record(s), exceeding remaining stream bytes."));
                return false;
            }
            stream.Seek(payloadBytes, SeekOrigin.Current);
        }
        else
        {
            if (payloadBytes > nonSeekSkipBudget)
            {
                warnings.Add(new(AssetRightsWarningCodes.HeaderBudgetExceeded, $"Skipping non-seekable VMD section '{sectionName}' exceeds MaxHeaderBytes."));
                return false;
            }
            if (!TrySkipBytes(stream, payloadBytes))
            {
                warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"Non-seekable VMD stream ended inside section '{sectionName}'."));
                return false;
            }
            nonSeekSkipBudget -= payloadBytes;
        }

        count = (int)rawCount;
        return true;
    }

    private static void TryReadVmdTailCount(
        Stream stream,
        int minimumRecordBytes,
        string sectionName,
        List<AssetRightsParseWarning> warnings,
        out int count)
    {
        count = 0;
        Span<byte> countBytes = stackalloc byte[4];
        int read = ReadUpTo(stream, countBytes);
        if (read == 0)
            return;
        if (read < 4)
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"VMD section '{sectionName}' count was truncated."));
            return;
        }

        uint rawCount = BinaryPrimitives.ReadUInt32LittleEndian(countBytes);
        if (rawCount > VmdMaxElementCount)
        {
            warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"VMD section '{sectionName}' count ({rawCount}) exceeds safety limit."));
            return;
        }

        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if ((long)rawCount * minimumRecordBytes > remaining)
            {
                warnings.Add(new(AssetRightsWarningCodes.TruncatedData, $"VMD section '{sectionName}' declares {rawCount} record(s), exceeding remaining stream bytes."));
                return;
            }
        }

        count = (int)rawCount;
    }

    private static string DecodeVpdText(
        byte[] bytes,
        VpdTextEncoding mode,
        bool wasBudgetTruncated,
        List<AssetRightsParseWarning> warnings,
        out string detectedEncoding,
        out int? ansiCodePage)
    {
        ansiCodePage = null;
        ReadOnlySpan<byte> span = bytes;

        if (mode == VpdTextEncoding.Cp932)
        {
            detectedEncoding = "CP932";
            ansiCodePage = 932;
            if (TryDecodeAnsiWithOptionalTrim(Cp932Strict, span, wasBudgetTruncated, out string cp932))
                return cp932;
            warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, "VPD input contains invalid CP932 bytes; decoded with replacement characters."));
            return Cp932Lossy.GetString(span);
        }

        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            detectedEncoding = "UTF-8-BOM";
            ReadOnlySpan<byte> body = span[3..];
            if (TryDecodeUtf8WithOptionalTrim(body, wasBudgetTruncated, out string utf8Bom))
                return utf8Bom;
            warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, "VPD UTF-8 BOM input contains invalid UTF-8 bytes; decoded with replacement characters."));
            return Utf8Lossy.GetString(body);
        }

        if (mode == VpdTextEncoding.Utf8)
        {
            detectedEncoding = "UTF-8";
            if (TryDecodeUtf8WithOptionalTrim(span, wasBudgetTruncated, out string utf8Only))
                return utf8Only;
            warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, "VPD input contains invalid UTF-8 bytes; decoded with replacement characters."));
            return Utf8Lossy.GetString(span);
        }

        if (TryDecodeUtf8WithOptionalTrim(span, wasBudgetTruncated, out string utf8Auto))
        {
            detectedEncoding = "UTF-8";
            return utf8Auto;
        }

        if (TryDecodeAnsiWithOptionalTrim(Cp932Strict, span, wasBudgetTruncated, out string cp932Auto))
        {
            detectedEncoding = "CP932";
            ansiCodePage = 932;
            return cp932Auto;
        }

        warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, "VPD input failed strict UTF-8 and CP932 decoding; decoded with replacement characters."));
        detectedEncoding = "UTF-8";
        return Utf8Lossy.GetString(span);
    }

    private static string SplitVpdComment(string line, out string? comment)
    {
        int index = line.IndexOf("//", StringComparison.Ordinal);
        if (index < 0)
        {
            comment = null;
            return line;
        }
        comment = line[(index + 2)..];
        return line[..index];
    }

    private static void TryAddVpdComment(string? rawComment, List<string> target, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(rawComment))
            return;

        string cleaned = rawComment.TrimStart('/').Trim();
        if (cleaned.Length == 0 || IsPureSeparatorLine(cleaned))
            return;

        if (seen.Add(cleaned))
            target.Add(cleaned);
    }

    private static bool IsPureSeparatorLine(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c))
                return false;
            if (!char.IsWhiteSpace(c) && !IsSeparatorGlyph(c))
                return false;
        }
        return true;
    }

    private static bool IsSeparatorGlyph(char c) =>
        c is '-' or '=' or '*' or '_' or '/' or '\\' or '~' or '#' or '+' or ':' or '.' or '!' or '|'
            or '─' or '━' or '―' or '‐' or '＝' or '＊' or '・' or '～' or '＿' or '■' or '□' or '◆' or '◇';

    private static string ExtractSafeBaseFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string trimmed = raw.Trim();
        int sep = trimmed.LastIndexOfAny(['/', '\\', ':']);
        string candidate = sep >= 0 ? trimmed[(sep + 1)..].Trim() : trimmed;
        if (candidate.Length == 0)
            return string.Empty;

        var builder = new StringBuilder(candidate.Length);
        for (int i = 0; i < candidate.Length; i++)
        {
            char c = candidate[i];
            if (c >= 0x20 && c != 0x7F)
                builder.Append(c);
        }

        string cleaned = builder.ToString().Trim();
        return cleaned is "" or "." or ".." ? string.Empty : cleaned;
    }

    private static bool TryDecodeCompanionReadme(
        byte[] bytes,
        int defaultAnsiCodePage,
        bool wasBudgetTruncated,
        List<AssetRightsParseWarning> warnings,
        out string text,
        out string detectedEncoding,
        out int? ansiCodePage)
    {
        text = string.Empty;
        detectedEncoding = "UTF-8";
        ansiCodePage = null;
        ReadOnlySpan<byte> span = bytes;

        // 1. UTF-8 BOM.
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            if (ContainsNullByte(span[..Math.Min(span.Length, BinaryProbeBytes)]))
            {
                warnings.Add(new(AssetRightsWarningCodes.BinaryFileSkipped, "Companion Readme contains NUL bytes and was skipped as binary."));
                return false;
            }

            detectedEncoding = "UTF-8-BOM";
            ReadOnlySpan<byte> body = span[3..];
            if (TryDecodeUtf8WithOptionalTrim(body, wasBudgetTruncated, out text))
                return true;

            warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, "UTF-8 BOM Readme contains invalid UTF-8 bytes; decoded with replacement characters."));
            text = Utf8Lossy.GetString(body);
            return true;
        }

        // 2. UTF-16LE / UTF-16BE BOM (checked before raw NUL probe because valid UTF-16 ASCII contains 0x00 bytes).
        if (span.Length >= 2 && ((span[0] == 0xFF && span[1] == 0xFE) || (span[0] == 0xFE && span[1] == 0xFF)))
        {
            bool bigEndian = span[0] == 0xFE;
            detectedEncoding = bigEndian ? "UTF-16BE-BOM" : "UTF-16LE-BOM";
            ReadOnlySpan<byte> body = span[2..];
            if ((body.Length & 1) != 0)
            {
                if (!wasBudgetTruncated)
                    warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, $"{detectedEncoding} Readme has odd payload byte length; trimmed trailing byte."));
                body = body[..^1];
            }

            Encoding strictUtf16 = bigEndian ? Utf16BeStrict : Utf16LeStrict;
            Encoding lossyUtf16 = bigEndian ? Utf16BeLossy : Utf16LeLossy;
            if (!TryDecodeSpan(strictUtf16, body, out text))
            {
                warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, $"{detectedEncoding} Readme contains invalid code units; decoded with replacement characters."));
                text = lossyUtf16.GetString(body);
            }

            if (text.AsSpan(0, Math.Min(text.Length, BinaryProbeChars)).Contains('\0'))
            {
                warnings.Add(new(AssetRightsWarningCodes.BinaryFileSkipped, "Companion Readme decoded to NUL characters and was skipped as binary."));
                text = string.Empty;
                return false;
            }

            return true;
        }

        // 3. Binary file protection: reject NUL bytes within first 8 KiB.
        if (ContainsNullByte(span[..Math.Min(span.Length, BinaryProbeBytes)]))
        {
            warnings.Add(new(AssetRightsWarningCodes.BinaryFileSkipped, "Companion Readme contains NUL bytes within the first 8 KiB and was skipped as binary."));
            return false;
        }

        // 4. Strict UTF-8 (no BOM).
        if (TryDecodeUtf8WithOptionalTrim(span, wasBudgetTruncated, out text))
        {
            detectedEncoding = "UTF-8";
            return true;
        }

        // 5. Legacy ANSI fallback: probe both CP932 and CP936 to detect encoding ambiguity.
        bool cp932Ok = TryDecodeAnsiWithOptionalTrim(Cp932Strict, span, wasBudgetTruncated, out string cp932Text);
        bool cp936Ok = TryDecodeAnsiWithOptionalTrim(Cp936Strict, span, wasBudgetTruncated, out string cp936Text);

        if (cp932Ok && cp936Ok)
        {
            int chosen = defaultAnsiCodePage;
            text = chosen == 936 ? cp936Text : cp932Text;
            detectedEncoding = $"CP{chosen}";
            ansiCodePage = chosen;

            if (!string.Equals(cp932Text, cp936Text, StringComparison.Ordinal))
            {
                warnings.Add(new(
                    AssetRightsWarningCodes.EncodingAmbiguous,
                    $"Readme bytes are valid in both CP932 and CP936 with different decoded text; selected CP{chosen} for review."));
            }
            return true;
        }

        if (cp932Ok)
        {
            text = cp932Text;
            detectedEncoding = "CP932";
            ansiCodePage = 932;
            return true;
        }

        if (cp936Ok)
        {
            text = cp936Text;
            detectedEncoding = "CP936";
            ansiCodePage = 936;
            return true;
        }

        warnings.Add(new(AssetRightsWarningCodes.InvalidEncoding, "Readme failed strict UTF-8, CP932, and CP936 decoding; decoded with replacement characters."));
        text = Utf8Lossy.GetString(span);
        detectedEncoding = "UTF-8";
        return true;
    }

    private static bool TryDecodeUtf8WithOptionalTrim(ReadOnlySpan<byte> bytes, bool allowBudgetTailTrim, out string decoded)
    {
        if (TryDecodeSpan(Utf8Strict, bytes, out decoded))
            return true;

        if (!allowBudgetTailTrim || bytes.Length <= 1)
            return false;

        // A budget cut can slice a multi-byte UTF-8 sequence (2-4 bytes) at the very end.
        int maxTrim = Math.Min(3, bytes.Length - 1);
        for (int trim = 1; trim <= maxTrim; trim++)
        {
            if (TryDecodeSpan(Utf8Strict, bytes[..^trim], out decoded))
                return true;
        }

        decoded = string.Empty;
        return false;
    }

    private static bool TryDecodeAnsiWithOptionalTrim(Encoding encoding, ReadOnlySpan<byte> bytes, bool allowBudgetTailTrim, out string decoded)
    {
        if (TryDecodeSpan(encoding, bytes, out decoded))
            return true;

        if (allowBudgetTailTrim && bytes.Length > 1 && TryDecodeSpan(encoding, bytes[..^1], out decoded))
            return true;

        decoded = string.Empty;
        return false;
    }

    private static bool TryDecodeSpan(Encoding encoding, ReadOnlySpan<byte> bytes, out string decoded)
    {
        try
        {
            decoded = encoding.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            decoded = string.Empty;
            return false;
        }
    }

    private static void AddBoundedFragment(
        List<RawRightsTextFragment> fragments,
        string sourceField,
        string? value,
        string encoding,
        int maxChars,
        List<AssetRightsParseWarning> warnings)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        string bounded = TruncateText(value, maxChars, warnings, sourceField, out bool truncated);
        fragments.Add(new(sourceField, bounded, encoding, truncated));
    }

    private static string TruncateText(string value, int maxChars, List<AssetRightsParseWarning> warnings, string fieldName, out bool truncated)
    {
        if (value.Length <= maxChars)
        {
            truncated = false;
            return value;
        }

        int cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
            cut--;

        truncated = true;
        warnings.Add(new(AssetRightsWarningCodes.ExtractedTextTruncated, $"Extracted text for '{fieldName}' exceeded {maxChars} characters and was truncated."));
        return value[..cut];
    }

    private static bool ContainsNullByte(ReadOnlySpan<byte> bytes) => bytes.IndexOf((byte)0) >= 0;

    private static bool TryReadExactly(Stream stream, Span<byte> destination)
    {
        int offset = 0;
        while (offset < destination.Length)
        {
            int read = stream.Read(destination[offset..]);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static int ReadUpTo(Stream stream, Span<byte> destination)
    {
        int offset = 0;
        while (offset < destination.Length)
        {
            int read = stream.Read(destination[offset..]);
            if (read == 0)
                break;
            offset += read;
        }
        return offset;
    }

    private static bool TrySkipBytes(Stream stream, long count)
    {
        byte[] buffer = new byte[Math.Min(8192, (int)Math.Min(count, 8192))];
        long remaining = count;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(remaining, buffer.Length);
            int read = stream.Read(buffer, 0, toRead);
            if (read == 0)
                return false;
            remaining -= read;
        }
        return true;
    }

    private static byte[] ReadBoundedBytes(Stream stream, int maxBytes, out bool exceededBudget)
    {
        exceededBudget = false;
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int remaining = maxBytes;

        while (remaining > 0)
        {
            int toRead = Math.Min(chunk.Length, remaining);
            int read = stream.Read(chunk, 0, toRead);
            if (read == 0)
                return buffer.ToArray();
            buffer.Write(chunk, 0, read);
            remaining -= read;
        }

        // Probe one additional byte to detect overflow without allocating unbounded memory.
        if (stream.ReadByte() >= 0)
            exceededBudget = true;

        return buffer.ToArray();
    }

    private static Encoding CreateLossyCodePage(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(codePage, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
    }

    private static void ValidateReadableStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("Input stream must be readable.", nameof(stream));
    }

    private static AssetRightsReadOptions ResolveOptions(AssetRightsReadOptions? options)
    {
        AssetRightsReadOptions resolved = options ?? DefaultOptions;
        resolved.Validate();
        return resolved;
    }
}
