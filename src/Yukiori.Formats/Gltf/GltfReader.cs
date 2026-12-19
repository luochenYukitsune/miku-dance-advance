// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yukiori.Formats.Gltf;

/// <summary>Bounded, self-contained BCL reader for glTF 2.0 JSON and GLB containers.</summary>
public static class GltfReader
{
    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly HashSet<string> KnownRootProperties = new(StringComparer.Ordinal)
    {
        "asset",
        "extensionsUsed",
        "extensionsRequired",
        "scene",
        "scenes",
        "nodes",
        "meshes",
        "skins",
        "materials",
        "textures",
        "images",
        "samplers",
        "accessors",
        "bufferViews",
        "buffers",
        "animations",
        "cameras",
        "extensions",
        "extras",
    };

    /// <summary>Reads a glTF 2.0 JSON or GLB document from <paramref name="stream"/> without closing it.</summary>
    public static GltfDocument Read(Stream stream, GltfReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        options ??= new GltfReadOptions();
        options.Validate();

        byte[] bytes = ReadBoundedBytes(stream, options.MaxInputBytes);
        return Read(bytes.AsMemory(), options);
    }

    /// <summary>Reads a glTF 2.0 JSON or GLB document from a byte array.</summary>
    public static GltfDocument Read(byte[] data, GltfReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Read(data.AsMemory(), options);
    }

    /// <summary>Reads a glTF 2.0 JSON or GLB document from memory.</summary>
    public static GltfDocument Read(ReadOnlyMemory<byte> data, GltfReadOptions? options = null)
    {
        options ??= new GltfReadOptions();
        options.Validate();

        if (data.Length == 0)
            throw new InvalidDataException("glTF input is empty.");
        if (data.Length > options.MaxInputBytes)
            throw new InvalidDataException($"glTF input length {data.Length} exceeds MaxInputBytes budget {options.MaxInputBytes}.");

        ReadOnlySpan<byte> span = data.Span;
        if (span.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(span) == GltfConstants.GlbMagic)
            return ParseGlb(span, options);

        return ParseJson(span, options, allowBom: true);
    }

    /// <summary>Reads a glTF 2.0 JSON or GLB document from a file path.</summary>
    public static GltfDocument Read(string path, GltfReadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        options ??= new GltfReadOptions();
        options.Validate();

        GltfReadOptions effective = options.BaseDirectory is null && options.ResolveExternalBuffers
            ? options with { BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(path)) }
            : options;

        using FileStream stream = File.OpenRead(path);
        return Read(stream, effective);
    }

    /// <summary>Reads a GLB 2.0 container strictly (rejects plain JSON).</summary>
    public static GltfDocument ReadGlb(Stream stream, GltfReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        options ??= new GltfReadOptions();
        options.Validate();

        byte[] bytes = ReadBoundedBytes(stream, options.MaxInputBytes);
        return ParseGlb(bytes, options);
    }

    /// <summary>Reads a standalone glTF 2.0 JSON document strictly (rejects GLB binary framing).</summary>
    public static GltfDocument ReadJson(Stream stream, GltfReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        options ??= new GltfReadOptions();
        options.Validate();

        byte[] bytes = ReadBoundedBytes(stream, options.MaxInputBytes);
        return ParseJson(bytes, options, allowBom: true);
    }

    /// <summary>
    /// Extracts only the bounded JSON payload from a GLB (Chunk 0, without reading trailing BIN buffers)
    /// or standalone glTF JSON stream. Malformed container framing is reported via <see cref="GltfJsonChunkReadResult.Status"/>.
    /// </summary>
    public static GltfJsonChunkReadResult TryReadJsonChunk(Stream stream, int maxJsonBytes = 4 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("Stream must be readable.", nameof(stream));
        if (maxJsonBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxJsonBytes), "maxJsonBytes must be positive.");

        byte[] firstFour = new byte[4];
        int initialRead = ReadUpTo(stream, firstFour);
        if (initialRead == 0)
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.Empty,
                ErrorMessage = "glTF/GLB stream is empty.",
            };
        }

        if (initialRead == 4 && BinaryPrimitives.ReadUInt32LittleEndian(firstFour) == GltfConstants.GlbMagic)
            return TryReadGlbJsonChunk(stream, maxJsonBytes);

        return TryReadPlainGltfJsonChunk(stream, firstFour.AsSpan(0, initialRead), maxJsonBytes);
    }

    /// <summary>
    /// Extracts only the bounded JSON payload from an in-memory GLB or standalone glTF JSON buffer
    /// without parsing trailing BIN buffers.
    /// </summary>
    public static GltfJsonChunkReadResult TryReadJsonChunk(ReadOnlyMemory<byte> data, int maxJsonBytes = 4 * 1024 * 1024)
    {
        if (maxJsonBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxJsonBytes), "maxJsonBytes must be positive.");

        using Stream stream = CreateReadOnlyStream(data);
        return TryReadJsonChunk(stream, maxJsonBytes);
    }

    internal static Stream CreateReadOnlyStream(ReadOnlyMemory<byte> data)
    {
        if (MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) && segment.Array is not null)
            return new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false, publiclyVisible: false);

        return new ReadOnlyMemoryStream(data);
    }

    private static GltfJsonChunkReadResult TryReadGlbJsonChunk(Stream stream, int maxJsonBytes)
    {
        Span<byte> glbRest = stackalloc byte[8];
        if (!TryReadExactly(stream, glbRest))
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.TruncatedData,
                ContainerFormat = GltfContainerFormat.Glb,
                ErrorMessage = "GLB header ended before completing 12 bytes.",
            };
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(glbRest[..4]);
        uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(glbRest.Slice(4, 4));
        if (version != GltfConstants.GlbVersion)
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.UnsupportedVersion,
                ContainerFormat = GltfContainerFormat.Glb,
                ErrorMessage = $"Unsupported GLB version {version}; expected {GltfConstants.GlbVersion}.",
            };
        }

        const int MinHeaderAndChunkHeader = GltfConstants.GlbHeaderLength + GltfConstants.GlbChunkHeaderLength;
        if (totalLength < MinHeaderAndChunkHeader)
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.TruncatedData,
                ContainerFormat = GltfContainerFormat.Glb,
                ErrorMessage = $"GLB declared total length {totalLength} is smaller than minimum header plus chunk header ({MinHeaderAndChunkHeader} bytes).",
            };
        }

        Span<byte> chunkHeader = stackalloc byte[GltfConstants.GlbChunkHeaderLength];
        if (!TryReadExactly(stream, chunkHeader))
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.TruncatedData,
                ContainerFormat = GltfContainerFormat.Glb,
                ErrorMessage = "GLB stream ended before completing Chunk 0 header.",
            };
        }

        uint chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[..4]);
        uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(4, 4));
        if (chunkType != GltfConstants.GlbJsonChunkType)
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.InvalidSignature,
                ContainerFormat = GltfContainerFormat.Glb,
                ErrorMessage = $"GLB Chunk 0 is not a JSON chunk (found 0x{chunkType:X8}).",
            };
        }

        if (chunkLength == 0)
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.MalformedJson,
                ContainerFormat = GltfContainerFormat.Glb,
                ErrorMessage = "GLB Chunk 0 JSON payload is empty.",
            };
        }

        if (chunkLength > (uint)maxJsonBytes)
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.BudgetExceeded,
                ContainerFormat = GltfContainerFormat.Glb,
                ErrorMessage = $"GLB JSON chunk ({chunkLength} bytes) exceeds configured maxJsonBytes ({maxJsonBytes}).",
            };
        }

        if ((long)MinHeaderAndChunkHeader + chunkLength > totalLength)
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.TruncatedData,
                ContainerFormat = GltfContainerFormat.Glb,
                ErrorMessage = "GLB JSON chunk length exceeds declared container total length.",
            };
        }

        byte[] jsonBytes = new byte[chunkLength];
        if (!TryReadExactly(stream, jsonBytes))
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.TruncatedData,
                ContainerFormat = GltfContainerFormat.Glb,
                ErrorMessage = "GLB stream ended before completing Chunk 0 JSON bytes.",
            };
        }

        return new GltfJsonChunkReadResult
        {
            Status = GltfJsonChunkReadStatus.Ok,
            ContainerFormat = GltfContainerFormat.Glb,
            JsonBytes = jsonBytes,
        };
    }

    private static GltfJsonChunkReadResult TryReadPlainGltfJsonChunk(Stream stream, ReadOnlySpan<byte> prefix, int maxJsonBytes)
    {
        int offset = 0;
        if (prefix.Length >= 3 && prefix[0] == 0xEF && prefix[1] == 0xBB && prefix[2] == 0xBF)
            offset = 3;

        while (offset < prefix.Length && IsAsciiJsonWhitespace(prefix[offset]))
            offset++;

        bool sawOpenBrace = false;
        if (offset < prefix.Length)
        {
            if (prefix[offset] != (byte)'{')
                return InvalidSignatureResult();
            sawOpenBrace = true;
        }
        else if (prefix.Length < 4)
        {
            return InvalidSignatureResult();
        }

        int totalRead = prefix.Length;
        if (totalRead > maxJsonBytes)
        {
            return new GltfJsonChunkReadResult
            {
                Status = GltfJsonChunkReadStatus.BudgetExceeded,
                ContainerFormat = sawOpenBrace ? GltfContainerFormat.Json : null,
                ErrorMessage = $"glTF JSON input exceeds configured maxJsonBytes ({maxJsonBytes}).",
            };
        }

        byte firstJsonByte = 0;
        if (!sawOpenBrace)
        {
            Span<byte> single = stackalloc byte[1];
            while (true)
            {
                int read = stream.Read(single);
                if (read == 0)
                    return InvalidSignatureResult();

                byte b = single[0];
                if (!IsAsciiJsonWhitespace(b))
                {
                    if (b != (byte)'{')
                        return InvalidSignatureResult();

                    sawOpenBrace = true;
                    firstJsonByte = b;
                    totalRead++;
                    if (totalRead > maxJsonBytes)
                    {
                        return new GltfJsonChunkReadResult
                        {
                            Status = GltfJsonChunkReadStatus.BudgetExceeded,
                            ContainerFormat = GltfContainerFormat.Json,
                            ErrorMessage = $"glTF JSON input exceeds configured maxJsonBytes ({maxJsonBytes}).",
                        };
                    }
                    break;
                }

                totalRead++;
                if (totalRead > maxJsonBytes)
                {
                    return new GltfJsonChunkReadResult
                    {
                        Status = GltfJsonChunkReadStatus.BudgetExceeded,
                        ContainerFormat = null,
                        ErrorMessage = $"glTF JSON input exceeds configured maxJsonBytes ({maxJsonBytes}).",
                    };
                }
            }
        }

        int remainingBudget = maxJsonBytes - totalRead;
        using MemoryStream memory = new(Math.Min(maxJsonBytes, 4096));
        if (offset < prefix.Length)
            memory.Write(prefix[offset..]);
        else
            memory.WriteByte(firstJsonByte);

        int scratchSize = (int)Math.Min(16 * 1024, Math.Max((long)remainingBudget + 1, 64));
        byte[] scratch = new byte[scratchSize];
        int totalTail = 0;
        while (true)
        {
            int toRead = (int)Math.Min(scratch.Length, (long)(remainingBudget - totalTail) + 1);
            int read = stream.Read(scratch, 0, toRead);
            if (read == 0)
                break;

            totalTail += read;
            if (totalTail > remainingBudget)
            {
                return new GltfJsonChunkReadResult
                {
                    Status = GltfJsonChunkReadStatus.BudgetExceeded,
                    ContainerFormat = GltfContainerFormat.Json,
                    ErrorMessage = $"glTF JSON input exceeds configured maxJsonBytes ({maxJsonBytes}).",
                };
            }

            memory.Write(scratch, 0, read);
        }

        return new GltfJsonChunkReadResult
        {
            Status = GltfJsonChunkReadStatus.Ok,
            ContainerFormat = GltfContainerFormat.Json,
            JsonBytes = memory.ToArray(),
        };
    }

    private static bool IsAsciiJsonWhitespace(byte b)
        => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static GltfJsonChunkReadResult InvalidSignatureResult() => new()
    {
        Status = GltfJsonChunkReadStatus.InvalidSignature,
        ErrorMessage = "Expected GLB ('glTF') binary container or glTF JSON object.",
    };

    private sealed class ReadOnlyMemoryStream(ReadOnlyMemory<byte> data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            int available = data.Length - _position;
            if (available <= 0 || buffer.Length == 0)
                return 0;

            int toCopy = Math.Min(buffer.Length, available);
            data.Span.Slice(_position, toCopy).CopyTo(buffer);
            _position += toCopy;
            return toCopy;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static bool TryReadExactly(Stream stream, Span<byte> buffer)
        => ReadUpTo(stream, buffer) == buffer.Length;

    private static byte[] ReadBoundedBytes(Stream stream, long maxInputBytes)
    {
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (remaining < 0)
                throw new InvalidDataException("Stream position is past end of stream.");
            if (remaining > maxInputBytes)
                throw new InvalidDataException($"glTF stream length {remaining} exceeds MaxInputBytes budget {maxInputBytes}.");
        }

        using MemoryStream memory = new();
        byte[] scratch = new byte[64 * 1024];
        long totalRead = 0;

        while (true)
        {
            long remainingBudget = maxInputBytes - totalRead;
            int toRead = (int)Math.Min(scratch.Length, remainingBudget + 1);
            int read = stream.Read(scratch, 0, toRead);
            if (read == 0)
                break;

            totalRead += read;
            if (totalRead > maxInputBytes)
                throw new InvalidDataException($"glTF input exceeded MaxInputBytes budget of {maxInputBytes} bytes.");

            memory.Write(scratch, 0, read);
        }

        return memory.ToArray();
    }

    private static GltfDocument ParseGlb(ReadOnlySpan<byte> bytes, GltfReadOptions options)
    {
        if (bytes.Length < GltfConstants.GlbHeaderLength)
            throw new InvalidDataException($"GLB header is truncated ({bytes.Length} bytes; minimum {GltfConstants.GlbHeaderLength}).");

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes[0..4]);
        if (magic != GltfConstants.GlbMagic)
            throw new InvalidDataException($"Invalid GLB magic 0x{magic:X8}; expected 0x{GltfConstants.GlbMagic:X8}.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..8]);
        if (version != GltfConstants.GlbVersion)
            throw new InvalidDataException($"Unsupported GLB version {version}; expected {GltfConstants.GlbVersion}.");

        uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..12]);
        if (declaredLength < GltfConstants.GlbHeaderLength)
            throw new InvalidDataException($"GLB declared length {declaredLength} is smaller than header size {GltfConstants.GlbHeaderLength}.");
        if ((declaredLength % 4) != 0)
            throw new InvalidDataException($"GLB declared length {declaredLength} is not 4-byte aligned.");
        if (declaredLength > options.MaxInputBytes)
            throw new InvalidDataException($"GLB declared length {declaredLength} exceeds MaxInputBytes budget {options.MaxInputBytes}.");
        if (declaredLength != (uint)bytes.Length)
            throw new InvalidDataException($"GLB declared length {declaredLength} does not match actual stream length {bytes.Length}.");

        long offset = GltfConstants.GlbHeaderLength;
        int chunkIndex = 0;
        ReadOnlySpan<byte> jsonChunk = default;
        bool hasJsonChunk = false;
        ReadOnlySpan<byte> binChunk = default;
        bool hasBinChunk = false;
        List<GltfGlbChunk> additionalChunks = [];

        while (offset < declaredLength)
        {
            if (declaredLength - offset < GltfConstants.GlbChunkHeaderLength)
                throw new InvalidDataException($"GLB chunk {chunkIndex} header is truncated at offset {offset}.");

            uint chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice((int)offset, 4));
            uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice((int)offset + 4, 4));

            if ((chunkLength % 4) != 0)
                throw new InvalidDataException($"GLB chunk {chunkIndex} (type 0x{chunkType:X8}) length {chunkLength} is not 4-byte aligned.");

            long dataStart = offset + GltfConstants.GlbChunkHeaderLength;
            long chunkEnd = dataStart + chunkLength; // 64-bit arithmetic prevents uint32 wraparound.
            if (chunkEnd > declaredLength)
                throw new InvalidDataException($"GLB chunk {chunkIndex} (type 0x{chunkType:X8}) range [{dataStart}, {chunkEnd}) exceeds GLB length {declaredLength}.");

            ReadOnlySpan<byte> chunkPayload = bytes.Slice((int)dataStart, (int)chunkLength);
            if (chunkIndex == 0)
            {
                if (chunkType != GltfConstants.GlbJsonChunkType)
                    throw new InvalidDataException($"First GLB chunk must be JSON (0x{GltfConstants.GlbJsonChunkType:X8}), found 0x{chunkType:X8}.");
                if (chunkLength == 0)
                    throw new InvalidDataException("GLB JSON chunk is empty.");
                if (chunkLength > (uint)options.MaxJsonBytes)
                    throw new InvalidDataException($"GLB JSON chunk length {chunkLength} exceeds MaxJsonBytes budget {options.MaxJsonBytes}.");
                jsonChunk = chunkPayload;
                hasJsonChunk = true;
            }
            else if (chunkType == GltfConstants.GlbJsonChunkType)
            {
                throw new InvalidDataException($"Duplicate GLB JSON chunk encountered at chunk index {chunkIndex}.");
            }
            else if (chunkType == GltfConstants.GlbBinChunkType)
            {
                if (chunkIndex != 1 || hasBinChunk)
                    throw new InvalidDataException($"GLB BIN chunk must appear only as chunk index 1 (found at index {chunkIndex}).");
                if (chunkLength > (uint)options.MaxBufferBytes)
                    throw new InvalidDataException($"GLB BIN chunk length {chunkLength} exceeds MaxBufferBytes budget {options.MaxBufferBytes}.");
                binChunk = chunkPayload;
                hasBinChunk = true;
            }
            else
            {
                if (chunkLength > (uint)options.MaxBufferBytes)
                    throw new InvalidDataException($"GLB custom chunk 0x{chunkType:X8} length {chunkLength} exceeds MaxBufferBytes budget {options.MaxBufferBytes}.");
                additionalChunks.Add(new GltfGlbChunk
                {
                    ChunkType = chunkType,
                    Data = chunkPayload.ToArray(),
                });
            }

            offset = chunkEnd;
            chunkIndex++;
        }

        if (!hasJsonChunk)
            throw new InvalidDataException("GLB container has no JSON chunk.");

        return ParseJsonCore(
            jsonChunk,
            hasBinChunk ? binChunk : default,
            hasBinChunk,
            isGlb: true,
            additionalChunks,
            options,
            allowBom: false);
    }

    private static GltfDocument ParseJson(ReadOnlySpan<byte> jsonBytes, GltfReadOptions options, bool allowBom)
    {
        if (jsonBytes.Length > options.MaxJsonBytes)
            throw new InvalidDataException($"glTF JSON length {jsonBytes.Length} exceeds MaxJsonBytes budget {options.MaxJsonBytes}.");

        return ParseJsonCore(
            jsonBytes,
            binChunk: default,
            hasBinChunk: false,
            isGlb: false,
            additionalChunks: [],
            options,
            allowBom);
    }

    private static GltfDocument ParseJsonCore(
        ReadOnlySpan<byte> jsonBytes,
        ReadOnlySpan<byte> binChunk,
        bool hasBinChunk,
        bool isGlb,
        IReadOnlyList<GltfGlbChunk> additionalChunks,
        GltfReadOptions options,
        bool allowBom)
    {
        if (jsonBytes.Length >= 3 && jsonBytes[0] == 0xEF && jsonBytes[1] == 0xBB && jsonBytes[2] == 0xBF)
        {
            if (!allowBom)
                throw new InvalidDataException("GLB JSON chunk must not contain a UTF-8 BOM.");
            jsonBytes = jsonBytes[3..];
        }

        string jsonText;
        try
        {
            jsonText = Utf8Strict.GetString(jsonBytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("glTF JSON payload contains invalid UTF-8 byte sequences.", ex);
        }

        JsonNode? rootNode;
        try
        {
            JsonDocumentOptions docOptions = new()
            {
                MaxDepth = options.MaxJsonDepth,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            };
            rootNode = JsonNode.Parse(jsonText, documentOptions: docOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed glTF JSON: {ex.Message}", ex);
        }

        if (rootNode is not JsonObject root)
            throw new InvalidDataException("glTF JSON root must be an object.");

        GltfAsset asset = ParseAsset(GetRequiredObject(root, "asset", "root"));
        IReadOnlyList<string> extensionsUsed = ParseStringArray(root, "extensionsUsed", "root");
        IReadOnlyList<string> extensionsRequired = ParseStringArray(root, "extensionsRequired", "root");
        int? scene = GetOptionalNonNegativeInt(root, "scene", "root");
        IReadOnlyList<GltfScene> scenes = ParseObjectArray(root, "scenes", "root", ParseScene);
        IReadOnlyList<GltfNode> nodes = ParseObjectArray(root, "nodes", "root", ParseNode);
        IReadOnlyList<GltfMesh> meshes = ParseObjectArray(root, "meshes", "root", ParseMesh);
        IReadOnlyList<GltfSkin> skins = ParseObjectArray(root, "skins", "root", ParseSkin);
        IReadOnlyList<GltfMaterial> materials = ParseObjectArray(root, "materials", "root", ParseMaterial);
        IReadOnlyList<GltfTexture> textures = ParseObjectArray(root, "textures", "root", ParseTexture);
        IReadOnlyList<GltfImage> images = ParseObjectArray(root, "images", "root", ParseImage);
        IReadOnlyList<GltfSampler> samplers = ParseObjectArray(root, "samplers", "root", ParseSampler);
        IReadOnlyList<GltfAccessor> accessors = ParseObjectArray(root, "accessors", "root", ParseAccessor);
        IReadOnlyList<GltfBufferView> bufferViews = ParseObjectArray(root, "bufferViews", "root", ParseBufferView);
        IReadOnlyList<GltfBuffer> buffers = ParseBuffers(root, binChunk, hasBinChunk, isGlb, options);
        IReadOnlyList<GltfAnimation> animations = ParseObjectArray(root, "animations", "root", ParseAnimation);
        IReadOnlyList<GltfCamera> cameras = ParseObjectArray(root, "cameras", "root", ParseCamera);

        Dictionary<string, JsonNode?> additionalProperties = new(StringComparer.Ordinal);
        foreach ((string key, JsonNode? val) in root)
        {
            if (!KnownRootProperties.Contains(key))
                additionalProperties[key] = val?.DeepClone();
        }

        GltfDocument document = new()
        {
            Asset = asset,
            ExtensionsUsed = extensionsUsed,
            ExtensionsRequired = extensionsRequired,
            Scene = scene,
            Scenes = scenes,
            Nodes = nodes,
            Meshes = meshes,
            Skins = skins,
            Materials = materials,
            Textures = textures,
            Images = images,
            Samplers = samplers,
            Accessors = accessors,
            BufferViews = bufferViews,
            Buffers = buffers,
            Animations = animations,
            Cameras = cameras,
            Extensions = ParseExtensions(root, "root"),
            Extras = CloneOptionalNode(root, "extras"),
            AdditionalProperties = additionalProperties,
            AdditionalGlbChunks = additionalChunks,
            EffectiveMaxLogicalAccessorBytes = options.MaxLogicalAccessorBytes,
            EffectiveMaxTotalLogicalAccessorBytes = options.MaxTotalLogicalAccessorBytes,
        };

        GltfDocumentValidator.Validate(
            document,
            options.ValidateBufferBounds,
            options.MaxLogicalAccessorBytes,
            options.MaxTotalLogicalAccessorBytes);
        return document;
    }

    private static GltfAsset ParseAsset(JsonObject obj) => new()
    {
        Version = GetRequiredString(obj, "version", "asset"),
        MinVersion = GetOptionalString(obj, "minVersion", "asset"),
        Generator = GetOptionalString(obj, "generator", "asset"),
        Copyright = GetOptionalString(obj, "copyright", "asset"),
        Extensions = ParseExtensions(obj, "asset"),
        Extras = CloneOptionalNode(obj, "extras"),
    };

    private static GltfScene ParseScene(JsonObject obj, int index)
    {
        string path = $"scenes[{index}]";
        return new GltfScene
        {
            Name = GetOptionalString(obj, "name", path),
            Nodes = ParseNonNegativeIntArray(obj, "nodes", path),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfNode ParseNode(JsonObject obj, int index)
    {
        string path = $"nodes[{index}]";
        return new GltfNode
        {
            Name = GetOptionalString(obj, "name", path),
            Camera = GetOptionalNonNegativeInt(obj, "camera", path),
            Children = ParseNonNegativeIntArray(obj, "children", path),
            Skin = GetOptionalNonNegativeInt(obj, "skin", path),
            Matrix = ParseOptionalFloatArray(obj, "matrix", path),
            Mesh = GetOptionalNonNegativeInt(obj, "mesh", path),
            Rotation = ParseOptionalFloatArray(obj, "rotation", path),
            Scale = ParseOptionalFloatArray(obj, "scale", path),
            Translation = ParseOptionalFloatArray(obj, "translation", path),
            Weights = ParseOptionalFloatArray(obj, "weights", path),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfMesh ParseMesh(JsonObject obj, int index)
    {
        string path = $"meshes[{index}]";
        return new GltfMesh
        {
            Name = GetOptionalString(obj, "name", path),
            Primitives = ParseObjectArray(obj, "primitives", path, (primObj, pIdx) => ParsePrimitive(primObj, $"{path}.primitives[{pIdx}]")),
            Weights = ParseOptionalFloatArray(obj, "weights", path),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfMeshPrimitive ParsePrimitive(JsonObject obj, string path)
    {
        JsonObject attrObj = GetRequiredObject(obj, "attributes", path);
        Dictionary<string, int> attributes = ParseIntDictionary(attrObj, $"{path}.attributes");

        List<IReadOnlyDictionary<string, int>> targets = [];
        if (obj.TryGetPropertyValue("targets", out JsonNode? targetsNode) && targetsNode is not null)
        {
            if (targetsNode is not JsonArray arr)
                throw new InvalidDataException($"glTF {path}.targets must be an array.");
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject targetObj)
                    throw new InvalidDataException($"glTF {path}.targets[{i}] must be an object.");
                targets.Add(ParseIntDictionary(targetObj, $"{path}.targets[{i}]"));
            }
        }

        int modeValue = GetOptionalNonNegativeInt(obj, "mode", path) ?? (int)GltfPrimitiveMode.Triangles;
        if (modeValue > (int)GltfPrimitiveMode.TriangleFan)
            throw new InvalidDataException($"glTF {path}.mode ({modeValue}) is not a valid glTF primitive mode.");

        return new GltfMeshPrimitive
        {
            Attributes = attributes,
            Indices = GetOptionalNonNegativeInt(obj, "indices", path),
            Material = GetOptionalNonNegativeInt(obj, "material", path),
            Mode = (GltfPrimitiveMode)modeValue,
            Targets = targets,
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfSkin ParseSkin(JsonObject obj, int index)
    {
        string path = $"skins[{index}]";
        return new GltfSkin
        {
            Name = GetOptionalString(obj, "name", path),
            InverseBindMatrices = GetOptionalNonNegativeInt(obj, "inverseBindMatrices", path),
            Skeleton = GetOptionalNonNegativeInt(obj, "skeleton", path),
            Joints = ParseNonNegativeIntArray(obj, "joints", path),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfMaterial ParseMaterial(JsonObject obj, int index)
    {
        string path = $"materials[{index}]";
        return new GltfMaterial
        {
            Name = GetOptionalString(obj, "name", path),
            PbrMetallicRoughness = GetOptionalObject(obj, "pbrMetallicRoughness", path) is { } pbr ? ParsePbr(pbr, $"{path}.pbrMetallicRoughness") : null,
            NormalTexture = GetOptionalObject(obj, "normalTexture", path) is { } norm ? ParseNormalTexture(norm, $"{path}.normalTexture") : null,
            OcclusionTexture = GetOptionalObject(obj, "occlusionTexture", path) is { } occ ? ParseOcclusionTexture(occ, $"{path}.occlusionTexture") : null,
            EmissiveTexture = GetOptionalObject(obj, "emissiveTexture", path) is { } emi ? ParseTextureInfo(emi, $"{path}.emissiveTexture") : null,
            EmissiveFactor = ParseOptionalFloatArray(obj, "emissiveFactor", path),
            AlphaMode = GetOptionalString(obj, "alphaMode", path),
            AlphaCutoff = GetOptionalFloat(obj, "alphaCutoff", path),
            DoubleSided = GetOptionalBool(obj, "doubleSided", path),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfPbrMetallicRoughness ParsePbr(JsonObject obj, string path) => new()
    {
        BaseColorFactor = ParseOptionalFloatArray(obj, "baseColorFactor", path),
        BaseColorTexture = GetOptionalObject(obj, "baseColorTexture", path) is { } bct ? ParseTextureInfo(bct, $"{path}.baseColorTexture") : null,
        MetallicFactor = GetOptionalFloat(obj, "metallicFactor", path),
        RoughnessFactor = GetOptionalFloat(obj, "roughnessFactor", path),
        MetallicRoughnessTexture = GetOptionalObject(obj, "metallicRoughnessTexture", path) is { } mrt ? ParseTextureInfo(mrt, $"{path}.metallicRoughnessTexture") : null,
        Extensions = ParseExtensions(obj, path),
        Extras = CloneOptionalNode(obj, "extras"),
    };

    private static GltfTextureInfo ParseTextureInfo(JsonObject obj, string path) => new()
    {
        Index = GetRequiredNonNegativeInt(obj, "index", path),
        TexCoord = GetOptionalNonNegativeInt(obj, "texCoord", path),
        Extensions = ParseExtensions(obj, path),
        Extras = CloneOptionalNode(obj, "extras"),
    };

    private static GltfNormalTextureInfo ParseNormalTexture(JsonObject obj, string path) => new()
    {
        Index = GetRequiredNonNegativeInt(obj, "index", path),
        TexCoord = GetOptionalNonNegativeInt(obj, "texCoord", path),
        Scale = GetOptionalFloat(obj, "scale", path),
        Extensions = ParseExtensions(obj, path),
        Extras = CloneOptionalNode(obj, "extras"),
    };

    private static GltfOcclusionTextureInfo ParseOcclusionTexture(JsonObject obj, string path) => new()
    {
        Index = GetRequiredNonNegativeInt(obj, "index", path),
        TexCoord = GetOptionalNonNegativeInt(obj, "texCoord", path),
        Strength = GetOptionalFloat(obj, "strength", path),
        Extensions = ParseExtensions(obj, path),
        Extras = CloneOptionalNode(obj, "extras"),
    };

    private static GltfTexture ParseTexture(JsonObject obj, int index)
    {
        string path = $"textures[{index}]";
        return new GltfTexture
        {
            Name = GetOptionalString(obj, "name", path),
            Sampler = GetOptionalNonNegativeInt(obj, "sampler", path),
            Source = GetOptionalNonNegativeInt(obj, "source", path),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfImage ParseImage(JsonObject obj, int index)
    {
        string path = $"images[{index}]";
        return new GltfImage
        {
            Name = GetOptionalString(obj, "name", path),
            Uri = GetOptionalString(obj, "uri", path),
            MimeType = GetOptionalString(obj, "mimeType", path),
            BufferView = GetOptionalNonNegativeInt(obj, "bufferView", path),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfSampler ParseSampler(JsonObject obj, int index)
    {
        string path = $"samplers[{index}]";
        return new GltfSampler
        {
            Name = GetOptionalString(obj, "name", path),
            MagFilter = GetOptionalNonNegativeInt(obj, "magFilter", path),
            MinFilter = GetOptionalNonNegativeInt(obj, "minFilter", path),
            WrapS = GetOptionalNonNegativeInt(obj, "wrapS", path),
            WrapT = GetOptionalNonNegativeInt(obj, "wrapT", path),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfAccessor ParseAccessor(JsonObject obj, int index)
    {
        string path = $"accessors[{index}]";
        int componentTypeRaw = GetRequiredNonNegativeInt(obj, "componentType", path);
        GltfComponentType componentType = (GltfComponentType)componentTypeRaw;
        _ = GltfConstants.GetComponentByteSize(componentType);

        GltfAccessorSparse? sparse = null;
        if (GetOptionalObject(obj, "sparse", path) is { } sparseObj)
        {
            string sp = $"{path}.sparse";
            JsonObject idxObj = GetRequiredObject(sparseObj, "indices", sp);
            JsonObject valObj = GetRequiredObject(sparseObj, "values", sp);
            int idxCompRaw = GetRequiredNonNegativeInt(idxObj, "componentType", $"{sp}.indices");
            sparse = new GltfAccessorSparse
            {
                Count = GetRequiredNonNegativeInt(sparseObj, "count", sp),
                Indices = new GltfAccessorSparseIndices
                {
                    BufferView = GetRequiredNonNegativeInt(idxObj, "bufferView", $"{sp}.indices"),
                    ByteOffset = GetOptionalNonNegativeInt(idxObj, "byteOffset", $"{sp}.indices") ?? 0,
                    ComponentType = (GltfComponentType)idxCompRaw,
                    Extensions = ParseExtensions(idxObj, $"{sp}.indices"),
                    Extras = CloneOptionalNode(idxObj, "extras"),
                },
                Values = new GltfAccessorSparseValues
                {
                    BufferView = GetRequiredNonNegativeInt(valObj, "bufferView", $"{sp}.values"),
                    ByteOffset = GetOptionalNonNegativeInt(valObj, "byteOffset", $"{sp}.values") ?? 0,
                    Extensions = ParseExtensions(valObj, $"{sp}.values"),
                    Extras = CloneOptionalNode(valObj, "extras"),
                },
                Extensions = ParseExtensions(sparseObj, sp),
                Extras = CloneOptionalNode(sparseObj, "extras"),
            };
        }

        return new GltfAccessor
        {
            Name = GetOptionalString(obj, "name", path),
            BufferView = GetOptionalNonNegativeInt(obj, "bufferView", path),
            ByteOffset = GetOptionalNonNegativeInt(obj, "byteOffset", path) ?? 0,
            ComponentType = componentType,
            Normalized = GetOptionalBool(obj, "normalized", path) ?? false,
            Count = GetRequiredNonNegativeInt(obj, "count", path),
            Type = GetRequiredString(obj, "type", path),
            Min = ParseOptionalDoubleArray(obj, "min", path),
            Max = ParseOptionalDoubleArray(obj, "max", path),
            Sparse = sparse,
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfBufferView ParseBufferView(JsonObject obj, int index)
    {
        string path = $"bufferViews[{index}]";
        int? targetRaw = GetOptionalNonNegativeInt(obj, "target", path);
        GltfBufferTarget? target = null;
        if (targetRaw is int t)
        {
            if (t != (int)GltfBufferTarget.ArrayBuffer && t != (int)GltfBufferTarget.ElementArrayBuffer)
                throw new InvalidDataException($"glTF {path}.target ({t}) is not a valid bufferView target.");
            target = (GltfBufferTarget)t;
        }

        return new GltfBufferView
        {
            Name = GetOptionalString(obj, "name", path),
            Buffer = GetRequiredNonNegativeInt(obj, "buffer", path),
            ByteOffset = GetOptionalNonNegativeInt(obj, "byteOffset", path) ?? 0,
            ByteLength = GetRequiredNonNegativeInt(obj, "byteLength", path),
            ByteStride = GetOptionalNonNegativeInt(obj, "byteStride", path),
            Target = target,
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static IReadOnlyList<GltfBuffer> ParseBuffers(
        JsonObject root,
        ReadOnlySpan<byte> binChunk,
        bool hasBinChunk,
        bool isGlb,
        GltfReadOptions options)
    {
        if (!root.TryGetPropertyValue("buffers", out JsonNode? node) || node is null)
            return [];
        if (node is not JsonArray arr)
            throw new InvalidDataException("glTF root.buffers must be an array.");

        List<GltfBuffer> buffers = new(arr.Count);
        long totalBufferBytes = 0;
        for (int i = 0; i < arr.Count; i++)
        {
            string path = $"buffers[{i}]";
            if (arr[i] is not JsonObject obj)
                throw new InvalidDataException($"glTF {path} must be an object.");

            int byteLength = GetRequiredNonNegativeInt(obj, "byteLength", path);
            if (byteLength < 1)
                throw new InvalidDataException($"glTF {path}.byteLength ({byteLength}) must be positive.");
            if (byteLength > options.MaxBufferBytes)
                throw new InvalidDataException($"glTF {path}.byteLength ({byteLength}) exceeds MaxBufferBytes budget {options.MaxBufferBytes}.");

            long remainingTotalBudget = options.MaxTotalBufferBytes - totalBufferBytes;
            if (byteLength > remainingTotalBudget)
                throw new InvalidDataException($"glTF total buffer byteLength exceeds MaxTotalBufferBytes budget {options.MaxTotalBufferBytes} at {path}.");

            int effectiveMaxBufferBytes = (int)Math.Min(options.MaxBufferBytes, remainingTotalBudget);
            totalBufferBytes += byteLength;

            string? uri = GetOptionalString(obj, "uri", path);
            byte[]? data = null;

            if (uri is null)
            {
                if (i == 0 && isGlb)
                {
                    if (!hasBinChunk)
                        throw new InvalidDataException("GLB buffer[0] has no URI, but GLB contains no BIN chunk.");
                    if (byteLength > binChunk.Length)
                        throw new InvalidDataException($"GLB buffer[0].byteLength ({byteLength}) exceeds BIN chunk length ({binChunk.Length}).");
                    if (binChunk.Length - byteLength > 3)
                        throw new InvalidDataException($"GLB BIN chunk length ({binChunk.Length}) has excessive padding beyond buffer[0].byteLength ({byteLength}).");

                    data = binChunk[..byteLength].ToArray();
                }
            }
            else if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                data = DecodeDataUri(uri, byteLength, effectiveMaxBufferBytes, path);
            }
            else if (options.ResolveExternalBuffers && !string.IsNullOrWhiteSpace(options.BaseDirectory))
            {
                data = ReadExternalBuffer(uri, byteLength, options.BaseDirectory, effectiveMaxBufferBytes, path);
            }

            buffers.Add(new GltfBuffer
            {
                Name = GetOptionalString(obj, "name", path),
                Uri = uri,
                ByteLength = byteLength,
                Data = data,
                Extensions = ParseExtensions(obj, path),
                Extras = CloneOptionalNode(obj, "extras"),
            });
        }

        return buffers;
    }

    private static byte[] DecodeDataUri(string uri, int expectedByteLength, int maxBufferBytes, string path)
    {
        const string Base64Suffix = ";base64";
        int commaIndex = uri.IndexOf(',');
        if (commaIndex < 5)
            throw new InvalidDataException($"glTF {path}.uri is not a valid data URI.");

        string header = uri[5..commaIndex];
        if (!header.EndsWith(Base64Suffix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"glTF {path}.uri data URI header must end with ';base64'.");

        string mediaType = header[..^Base64Suffix.Length];
        if (mediaType.Length > 0 &&
            !mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) &&
            !mediaType.Equals("application/gltf-buffer", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"glTF {path}.uri data URI media type '{mediaType}' is not permitted for glTF buffers.");
        }

        if (expectedByteLength > maxBufferBytes)
            throw new InvalidDataException($"glTF {path} declared byteLength ({expectedByteLength}) exceeds buffer budget {maxBufferBytes}.");

        string payload = uri[(commaIndex + 1)..];
        long maxAllowedDecoded = Math.Min((long)maxBufferBytes, (long)expectedByteLength + 3L);
        long upperEstimate = ((long)payload.Length * 3L) / 4L + 3L;
        int allocSize = (int)Math.Min(maxAllowedDecoded, upperEstimate);
        byte[] decoded = new byte[allocSize];

        if (!Convert.TryFromBase64String(payload, decoded, out int bytesWritten))
            throw new InvalidDataException($"glTF {path}.uri contains invalid base64 data or exceeds permitted byteLength ({expectedByteLength}) / buffer budget ({maxBufferBytes}).");

        if (bytesWritten > maxBufferBytes)
            throw new InvalidDataException($"glTF {path} decoded data URI length ({bytesWritten}) exceeds buffer budget {maxBufferBytes}.");
        if (bytesWritten < expectedByteLength)
            throw new InvalidDataException($"glTF {path} decoded data URI length ({bytesWritten}) is smaller than declared byteLength ({expectedByteLength}).");
        if (bytesWritten - expectedByteLength > 3)
            throw new InvalidDataException($"glTF {path} decoded data URI length ({bytesWritten}) has excessive trailing bytes beyond declared byteLength ({expectedByteLength}).");

        return bytesWritten == expectedByteLength && decoded.Length == expectedByteLength
            ? decoded
            : decoded[..expectedByteLength];
    }

    private static byte[] ReadExternalBuffer(string uri, int expectedByteLength, string baseDirectory, int maxBufferBytes, string path)
    {
        if (string.IsNullOrWhiteSpace(uri))
            throw new InvalidDataException($"glTF {path}.uri must not be empty.");
        if (ContainsControlChars(uri))
            throw new InvalidDataException($"glTF {path}.uri must not contain control characters.");
        if (uri.IndexOfAny([':', '\\', '?', '#']) >= 0 || uri.StartsWith('/'))
            throw new InvalidDataException($"glTF {path}.uri must be a safe relative path without URI schemes, drive letters, ADS colons, backslashes, queries, or fragments.");
        if (Uri.TryCreate(uri, UriKind.Absolute, out _))
            throw new InvalidDataException($"glTF {path}.uri must not specify an absolute URI or scheme.");

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(uri);
        }
        catch (UriFormatException ex)
        {
            throw new InvalidDataException($"glTF {path}.uri could not be unescaped.", ex);
        }

        if (string.IsNullOrWhiteSpace(decoded) || ContainsControlChars(decoded))
            throw new InvalidDataException($"glTF {path}.uri contains invalid or control characters.");
        if (decoded.IndexOfAny([':', '\\', '?', '#']) >= 0 || Path.IsPathRooted(decoded) || decoded.StartsWith('/'))
            throw new InvalidDataException($"glTF {path}.uri must be a safe relative path.");

        string[] segments = decoded.Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            string segment = segments[i];
            if (segment.Length == 0 || segment == "." || segment == "..")
                throw new InvalidDataException($"glTF {path}.uri contains disallowed path segment '{segment}'.");
        }

        string rootFullPath = Path.GetFullPath(baseDirectory);
        if (!Directory.Exists(rootFullPath))
            throw new InvalidDataException($"glTF {path} base directory does not exist.");

        string rootFull = rootFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootFullPath
            : rootFullPath + Path.DirectorySeparatorChar;

        string candidate = Path.GetFullPath(Path.Combine(rootFull, Path.Combine(segments)));
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!candidate.StartsWith(rootFull, pathComparison))
            throw new InvalidDataException($"glTF {path}.uri escapes base directory.");

        string currentPath = rootFull;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            currentPath = Path.Combine(currentPath, segments[i]);
            DirectoryInfo dirInfo = new(currentPath);
            ValidateNoReparsePointOrLink(dirInfo, $"glTF {path} external buffer ancestor directory");
            if (!dirInfo.Exists)
                throw new InvalidDataException($"glTF {path} external buffer directory does not exist.");
        }

        FileInfo info = new(candidate);
        ValidateNoReparsePointOrLink(info, $"glTF {path} external buffer path");
        if (!info.Exists)
            throw new InvalidDataException($"glTF {path} external buffer file does not exist.");
        if (info.Length > maxBufferBytes)
            throw new InvalidDataException($"glTF {path} external buffer size ({info.Length}) exceeds MaxBufferBytes budget {maxBufferBytes}.");
        if (info.Length < expectedByteLength)
            throw new InvalidDataException($"glTF {path} external buffer size ({info.Length}) is smaller than declared byteLength ({expectedByteLength}).");

        byte[] bytes = new byte[expectedByteLength];
        using FileStream fs = File.OpenRead(candidate);
        fs.ReadExactly(bytes);
        return bytes;
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (char c in value)
        {
            if (c < 0x20 || c == 0x7F)
                return true;
        }
        return false;
    }

    private static void ValidateNoReparsePointOrLink(FileSystemInfo fsi, string description)
    {
        FileAttributes attrs = fsi.Attributes;
        if (attrs != (FileAttributes)(-1) && (attrs & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"{description} must not be a symbolic link or reparse point.");
        if (fsi.LinkTarget is not null)
            throw new InvalidDataException($"{description} must not be a symbolic link.");
        try
        {
            if (fsi.ResolveLinkTarget(returnFinalTarget: true) is not null)
                throw new InvalidDataException($"{description} must not resolve through a symbolic link or reparse point.");
        }
        catch (IOException)
        {
            // Non-existent path is handled by the caller's Exists check.
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidDataException($"{description} cannot be inspected for link targets.", ex);
        }
    }

    private static GltfAnimation ParseAnimation(JsonObject obj, int index)
    {
        string path = $"animations[{index}]";
        return new GltfAnimation
        {
            Name = GetOptionalString(obj, "name", path),
            Channels = ParseObjectArray(obj, "channels", path, (chObj, cIdx) => ParseAnimationChannel(chObj, $"{path}.channels[{cIdx}]")),
            Samplers = ParseObjectArray(obj, "samplers", path, (spObj, sIdx) => ParseAnimationSampler(spObj, $"{path}.samplers[{sIdx}]")),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfAnimationChannel ParseAnimationChannel(JsonObject obj, string path)
    {
        JsonObject targetObj = GetRequiredObject(obj, "target", path);
        return new GltfAnimationChannel
        {
            Sampler = GetRequiredNonNegativeInt(obj, "sampler", path),
            Target = new GltfAnimationChannelTarget
            {
                Node = GetOptionalNonNegativeInt(targetObj, "node", $"{path}.target"),
                Path = GetRequiredString(targetObj, "path", $"{path}.target"),
                Extensions = ParseExtensions(targetObj, $"{path}.target"),
                Extras = CloneOptionalNode(targetObj, "extras"),
            },
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static GltfAnimationSampler ParseAnimationSampler(JsonObject obj, string path) => new()
    {
        Input = GetRequiredNonNegativeInt(obj, "input", path),
        Interpolation = GetOptionalString(obj, "interpolation", path),
        Output = GetRequiredNonNegativeInt(obj, "output", path),
        Extensions = ParseExtensions(obj, path),
        Extras = CloneOptionalNode(obj, "extras"),
    };

    private static GltfCamera ParseCamera(JsonObject obj, int index)
    {
        string path = $"cameras[{index}]";
        return new GltfCamera
        {
            Name = GetOptionalString(obj, "name", path),
            Type = GetRequiredString(obj, "type", path),
            Perspective = GetOptionalObject(obj, "perspective", path)?.DeepClone().AsObject(),
            Orthographic = GetOptionalObject(obj, "orthographic", path)?.DeepClone().AsObject(),
            Extensions = ParseExtensions(obj, path),
            Extras = CloneOptionalNode(obj, "extras"),
        };
    }

    private static IReadOnlyDictionary<string, JsonNode?> ParseExtensions(JsonObject obj, string path)
    {
        if (!obj.TryGetPropertyValue("extensions", out JsonNode? extNode) || extNode is null)
            return GltfExtensibleObject.EmptyExtensions;
        if (extNode is not JsonObject extObj)
            throw new InvalidDataException($"glTF {path}.extensions must be an object.");

        Dictionary<string, JsonNode?> dict = new(StringComparer.Ordinal);
        foreach ((string key, JsonNode? val) in extObj)
            dict[key] = val?.DeepClone();
        return dict;
    }

    private static JsonNode? CloneOptionalNode(JsonObject obj, string name) =>
        obj.TryGetPropertyValue(name, out JsonNode? node) ? node?.DeepClone() : null;

    private static JsonObject GetRequiredObject(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            throw new InvalidDataException($"Missing required glTF object '{path}.{name}'.");
        if (node is not JsonObject child)
            throw new InvalidDataException($"glTF '{path}.{name}' must be an object.");
        return child;
    }

    private static JsonObject? GetOptionalObject(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is not JsonObject child)
            throw new InvalidDataException($"glTF '{path}.{name}' must be an object.");
        return child;
    }

    private static string GetRequiredString(JsonObject obj, string name, string path)
    {
        string? value = GetOptionalString(obj, name, path);
        if (value is null)
            throw new InvalidDataException($"Missing required glTF string '{path}.{name}'.");
        return value;
    }

    private static string? GetOptionalString(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is JsonValue val && val.TryGetValue(out string? s))
            return s;
        throw new InvalidDataException($"glTF '{path}.{name}' must be a string.");
    }

    private static bool? GetOptionalBool(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is JsonValue val && val.TryGetValue(out bool b))
            return b;
        throw new InvalidDataException($"glTF '{path}.{name}' must be a boolean.");
    }

    private static float? GetOptionalFloat(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        return ReadFiniteFloat(node, $"{path}.{name}");
    }

    private static int GetRequiredNonNegativeInt(JsonObject obj, string name, string path)
    {
        int? value = GetOptionalNonNegativeInt(obj, name, path);
        if (value is null)
            throw new InvalidDataException($"Missing required glTF integer '{path}.{name}'.");
        return value.Value;
    }

    private static int? GetOptionalNonNegativeInt(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        int parsed = ReadStrictInt32(node, $"{path}.{name}");
        if (parsed < 0)
            throw new InvalidDataException($"glTF '{path}.{name}' ({parsed}) must be non-negative.");
        return parsed;
    }

    private static int ReadStrictInt32(JsonNode node, string path)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue(out int i))
                return i;
            if (val.TryGetValue(out long l))
            {
                if (l < int.MinValue || l > int.MaxValue)
                    throw new InvalidDataException($"glTF integer '{path}' ({l}) overflows Int32.");
                return (int)l;
            }
            if (val.TryGetValue(out decimal d) && decimal.Truncate(d) == d && d >= int.MinValue && d <= int.MaxValue)
                return (int)d;
        }
        throw new InvalidDataException($"glTF '{path}' must be a 32-bit integer.");
    }

    private static float ReadFiniteFloat(JsonNode node, string path)
    {
        if (node is JsonValue val && val.TryGetValue(out double d) && double.IsFinite(d))
        {
            float f = (float)d;
            if (float.IsFinite(f))
                return f;
        }
        throw new InvalidDataException($"glTF '{path}' must be a finite 32-bit float.");
    }

    private static IReadOnlyList<string> ParseStringArray(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return [];
        if (node is not JsonArray arr)
            throw new InvalidDataException($"glTF '{path}.{name}' must be an array.");

        List<string> list = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is JsonValue val && val.TryGetValue(out string? s))
                list.Add(s);
            else
                throw new InvalidDataException($"glTF '{path}.{name}[{i}]' must be a string.");
        }
        return list;
    }

    private static IReadOnlyList<int> ParseNonNegativeIntArray(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return [];
        if (node is not JsonArray arr)
            throw new InvalidDataException($"glTF '{path}.{name}' must be an array.");

        List<int> list = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is null)
                throw new InvalidDataException($"glTF '{path}.{name}[{i}]' must be an integer.");
            int parsed = ReadStrictInt32(arr[i]!, $"{path}.{name}[{i}]");
            if (parsed < 0)
                throw new InvalidDataException($"glTF '{path}.{name}[{i}]' ({parsed}) must be non-negative.");
            list.Add(parsed);
        }
        return list;
    }

    private static IReadOnlyList<float>? ParseOptionalFloatArray(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is not JsonArray arr)
            throw new InvalidDataException($"glTF '{path}.{name}' must be an array.");

        float[] result = new float[arr.Count];
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is null)
                throw new InvalidDataException($"glTF '{path}.{name}[{i}]' must be a number.");
            result[i] = ReadFiniteFloat(arr[i]!, $"{path}.{name}[{i}]");
        }
        return result;
    }

    private static IReadOnlyList<double>? ParseOptionalDoubleArray(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is not JsonArray arr)
            throw new InvalidDataException($"glTF '{path}.{name}' must be an array.");

        double[] result = new double[arr.Count];
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is JsonValue val && val.TryGetValue(out double d) && double.IsFinite(d))
                result[i] = d;
            else
                throw new InvalidDataException($"glTF '{path}.{name}[{i}]' must be a finite number.");
        }
        return result;
    }

    private static Dictionary<string, int> ParseIntDictionary(JsonObject obj, string path)
    {
        Dictionary<string, int> dict = new(StringComparer.Ordinal);
        foreach ((string key, JsonNode? val) in obj)
        {
            if (val is null)
                throw new InvalidDataException($"glTF '{path}.{key}' must be an integer.");
            int parsed = ReadStrictInt32(val, $"{path}.{key}");
            if (parsed < 0)
                throw new InvalidDataException($"glTF '{path}.{key}' ({parsed}) must be non-negative.");
            dict[key] = parsed;
        }
        return dict;
    }

    private static IReadOnlyList<T> ParseObjectArray<T>(JsonObject obj, string name, string path, Func<JsonObject, int, T> factory)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return [];
        if (node is not JsonArray arr)
            throw new InvalidDataException($"glTF '{path}.{name}' must be an array.");

        List<T> result = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject itemObj)
                throw new InvalidDataException($"glTF '{path}.{name}[{i}]' must be an object.");
            result.Add(factory(itemObj, i));
        }
        return result;
    }
}
