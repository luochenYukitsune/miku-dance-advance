// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yukiori.Formats.Gltf;

/// <summary>Container encoding for a glTF 2.0 asset.</summary>
public enum GltfContainerFormat
{
    Json,
    Glb,
}

/// <summary>glTF 2.0 accessor component data types.</summary>
public enum GltfComponentType
{
    Byte = 5120,
    UnsignedByte = 5121,
    Short = 5122,
    UnsignedShort = 5123,
    UnsignedInt = 5125,
    Float = 5126,
}

/// <summary>glTF 2.0 mesh primitive topology modes.</summary>
public enum GltfPrimitiveMode
{
    Points = 0,
    Lines = 1,
    LineLoop = 2,
    LineStrip = 3,
    Triangles = 4,
    TriangleStrip = 5,
    TriangleFan = 6,
}

/// <summary>glTF 2.0 bufferView GPU target hints.</summary>
public enum GltfBufferTarget
{
    ArrayBuffer = 34962,
    ElementArrayBuffer = 34963,
}

/// <summary>Shared glTF 2.0 / GLB format constants and layout helpers.</summary>
public static class GltfConstants
{
    public const uint GlbMagic = 0x46546C67u; // "glTF"
    public const uint GlbVersion = 2u;
    public const uint GlbJsonChunkType = 0x4E4F534Au; // "JSON"
    public const uint GlbBinChunkType = 0x004E4942u; // "BIN\0"
    public const int GlbHeaderLength = 12;
    public const int GlbChunkHeaderLength = 8;

    public const long DefaultMaxTotalBufferBytes = 512L * 1024 * 1024;
    public const long DefaultMaxLogicalAccessorBytes = 64L * 1024 * 1024;
    public const long DefaultMaxTotalLogicalAccessorBytes = 256L * 1024 * 1024;

    public const string AccessorTypeScalar = "SCALAR";
    public const string AccessorTypeVec2 = "VEC2";
    public const string AccessorTypeVec3 = "VEC3";
    public const string AccessorTypeVec4 = "VEC4";
    public const string AccessorTypeMat2 = "MAT2";
    public const string AccessorTypeMat3 = "MAT3";
    public const string AccessorTypeMat4 = "MAT4";

    public static int GetComponentByteSize(GltfComponentType componentType) => componentType switch
    {
        GltfComponentType.Byte => 1,
        GltfComponentType.UnsignedByte => 1,
        GltfComponentType.Short => 2,
        GltfComponentType.UnsignedShort => 2,
        GltfComponentType.UnsignedInt => 4,
        GltfComponentType.Float => 4,
        _ => throw new InvalidDataException($"Unsupported glTF accessor componentType {(int)componentType}."),
    };

    public static int GetComponentCount(string accessorType) => accessorType switch
    {
        AccessorTypeScalar => 1,
        AccessorTypeVec2 => 2,
        AccessorTypeVec3 => 3,
        AccessorTypeVec4 => 4,
        AccessorTypeMat2 => 4,
        AccessorTypeMat3 => 9,
        AccessorTypeMat4 => 16,
        _ => throw new InvalidDataException($"Unsupported glTF accessor type '{accessorType}'."),
    };

    /// <summary>Computes tightly packed byte size of one accessor element, including glTF 2.0 4-byte matrix column alignment.</summary>
    public static int GetPackedElementByteSize(string accessorType, GltfComponentType componentType)
    {
        int componentSize = GetComponentByteSize(componentType);
        return accessorType switch
        {
            AccessorTypeMat2 => 2 * AlignTo4(2 * componentSize),
            AccessorTypeMat3 => 3 * AlignTo4(3 * componentSize),
            AccessorTypeMat4 => 4 * AlignTo4(4 * componentSize),
            _ => checked(GetComponentCount(accessorType) * componentSize),
        };
    }

    internal static int GetMatrixColumnStride(string accessorType, GltfComponentType componentType, out int columns, out int rows)
    {
        int componentSize = GetComponentByteSize(componentType);
        switch (accessorType)
        {
            case AccessorTypeMat2:
                columns = 2;
                rows = 2;
                return AlignTo4(rows * componentSize);
            case AccessorTypeMat3:
                columns = 3;
                rows = 3;
                return AlignTo4(rows * componentSize);
            case AccessorTypeMat4:
                columns = 4;
                rows = 4;
                return AlignTo4(rows * componentSize);
            default:
                columns = 0;
                rows = 0;
                return 0;
        }
    }

    internal static int AlignTo4(int value) => checked((value + 3) & ~3);

    internal static bool IsUnsignedIntegerComponentType(GltfComponentType componentType) =>
        componentType is GltfComponentType.UnsignedByte or GltfComponentType.UnsignedShort or GltfComponentType.UnsignedInt;
}

/// <summary>Bounded input options for reading glTF 2.0 / GLB assets.</summary>
public sealed record GltfReadOptions
{
    public long MaxInputBytes { get; init; } = 512L * 1024 * 1024;
    public int MaxJsonBytes { get; init; } = 64 * 1024 * 1024;
    public int MaxBufferBytes { get; init; } = 256 * 1024 * 1024;
    public long MaxTotalBufferBytes { get; init; } = GltfConstants.DefaultMaxTotalBufferBytes;
    public long MaxLogicalAccessorBytes { get; init; } = GltfConstants.DefaultMaxLogicalAccessorBytes;
    public long MaxTotalLogicalAccessorBytes { get; init; } = GltfConstants.DefaultMaxTotalLogicalAccessorBytes;
    public int MaxJsonDepth { get; init; } = 64;
    public bool ValidateBufferBounds { get; init; } = true;
    public bool ResolveExternalBuffers { get; init; }
    public string? BaseDirectory { get; init; }

    internal void Validate()
    {
        if (MaxInputBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxInputBytes), "MaxInputBytes must be positive.");
        if (MaxJsonBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxJsonBytes), "MaxJsonBytes must be positive.");
        if (MaxBufferBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxBufferBytes), "MaxBufferBytes must be positive.");
        if (MaxTotalBufferBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxTotalBufferBytes), "MaxTotalBufferBytes must be positive.");
        if (MaxLogicalAccessorBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxLogicalAccessorBytes), "MaxLogicalAccessorBytes must be positive.");
        if (MaxTotalLogicalAccessorBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxTotalLogicalAccessorBytes), "MaxTotalLogicalAccessorBytes must be positive.");
        if (MaxJsonDepth < 4) throw new ArgumentOutOfRangeException(nameof(MaxJsonDepth), "MaxJsonDepth must be at least 4.");
    }
}

/// <summary>Options controlling glTF 2.0 / GLB serialization.</summary>
public sealed record GltfWriteOptions
{
    public GltfContainerFormat Format { get; init; } = GltfContainerFormat.Glb;
    public bool WriteIndented { get; init; }
    public bool EmbedBinaryAsDataUri { get; init; } = true;
    public long MaxOutputBytes { get; init; } = 512L * 1024 * 1024;
    public bool ValidateBeforeWrite { get; init; } = true;

    internal void Validate()
    {
        if (MaxOutputBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxOutputBytes), "MaxOutputBytes must be positive.");
    }
}

/// <summary>Outcome of bounded header-only GLB Chunk 0 / glTF JSON payload extraction.</summary>
public enum GltfJsonChunkReadStatus
{
    Ok = 0,
    Empty = 1,
    InvalidSignature = 2,
    UnsupportedVersion = 3,
    TruncatedData = 4,
    BudgetExceeded = 5,
    MalformedJson = 6,
}

/// <summary>Bounded GLB Chunk 0 or standalone glTF JSON payload extracted without reading trailing BIN buffers.</summary>
public sealed record GltfJsonChunkReadResult
{
    public required GltfJsonChunkReadStatus Status { get; init; }
    public GltfContainerFormat? ContainerFormat { get; init; }
    public ReadOnlyMemory<byte> JsonBytes { get; init; }
    public string? ErrorMessage { get; init; }

    public bool IsSuccess => Status == GltfJsonChunkReadStatus.Ok;
}

/// <summary>Lightweight glTF 2.0 root <c>asset</c> header fields preserving explicit null when omitted.</summary>
public sealed record GltfHeaderAsset(
    string? Version = null,
    string? MinVersion = null,
    string? Generator = null,
    string? Copyright = null);

/// <summary>Preserved unknown GLB chunk for lossless passthrough.</summary>
public sealed record GltfGlbChunk
{
    public required uint ChunkType { get; init; }
    public required byte[] Data { get; init; }
}

/// <summary>Base contract for glTF 2.0 objects preserving unknown extensions and extras.</summary>
public abstract record GltfExtensibleObject
{
    public IReadOnlyDictionary<string, JsonNode?> Extensions { get; init; } = EmptyExtensions;
    public JsonNode? Extras { get; init; }

    internal static readonly IReadOnlyDictionary<string, JsonNode?> EmptyExtensions =
        new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
}

public sealed record GltfAsset : GltfExtensibleObject
{
    public required string Version { get; init; } = "2.0";
    public string? MinVersion { get; init; }
    public string? Generator { get; init; }
    public string? Copyright { get; init; }
}

public sealed record GltfScene : GltfExtensibleObject
{
    public string? Name { get; init; }
    public IReadOnlyList<int> Nodes { get; init; } = [];
}

public sealed record GltfNode : GltfExtensibleObject
{
    public string? Name { get; init; }
    public int? Camera { get; init; }
    public IReadOnlyList<int> Children { get; init; } = [];
    public int? Skin { get; init; }
    public IReadOnlyList<float>? Matrix { get; init; }
    public int? Mesh { get; init; }
    public IReadOnlyList<float>? Rotation { get; init; }
    public IReadOnlyList<float>? Scale { get; init; }
    public IReadOnlyList<float>? Translation { get; init; }
    public IReadOnlyList<float>? Weights { get; init; }
}

public sealed record GltfMesh : GltfExtensibleObject
{
    public string? Name { get; init; }
    public IReadOnlyList<GltfMeshPrimitive> Primitives { get; init; } = [];
    public IReadOnlyList<float>? Weights { get; init; }
}

public sealed record GltfMeshPrimitive : GltfExtensibleObject
{
    public IReadOnlyDictionary<string, int> Attributes { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);
    public int? Indices { get; init; }
    public int? Material { get; init; }
    public GltfPrimitiveMode Mode { get; init; } = GltfPrimitiveMode.Triangles;
    public IReadOnlyList<IReadOnlyDictionary<string, int>> Targets { get; init; } = [];
}

public sealed record GltfSkin : GltfExtensibleObject
{
    public string? Name { get; init; }
    public int? InverseBindMatrices { get; init; }
    public int? Skeleton { get; init; }
    public IReadOnlyList<int> Joints { get; init; } = [];
}

public sealed record GltfMaterial : GltfExtensibleObject
{
    public string? Name { get; init; }
    public GltfPbrMetallicRoughness? PbrMetallicRoughness { get; init; }
    public GltfNormalTextureInfo? NormalTexture { get; init; }
    public GltfOcclusionTextureInfo? OcclusionTexture { get; init; }
    public GltfTextureInfo? EmissiveTexture { get; init; }
    public IReadOnlyList<float>? EmissiveFactor { get; init; }
    public string? AlphaMode { get; init; }
    public float? AlphaCutoff { get; init; }
    public bool? DoubleSided { get; init; }
}

public sealed record GltfPbrMetallicRoughness : GltfExtensibleObject
{
    public IReadOnlyList<float>? BaseColorFactor { get; init; }
    public GltfTextureInfo? BaseColorTexture { get; init; }
    public float? MetallicFactor { get; init; }
    public float? RoughnessFactor { get; init; }
    public GltfTextureInfo? MetallicRoughnessTexture { get; init; }
}

public sealed record GltfTextureInfo : GltfExtensibleObject
{
    public required int Index { get; init; }
    public int? TexCoord { get; init; }
}

public sealed record GltfNormalTextureInfo : GltfExtensibleObject
{
    public required int Index { get; init; }
    public int? TexCoord { get; init; }
    public float? Scale { get; init; }
}

public sealed record GltfOcclusionTextureInfo : GltfExtensibleObject
{
    public required int Index { get; init; }
    public int? TexCoord { get; init; }
    public float? Strength { get; init; }
}

public sealed record GltfTexture : GltfExtensibleObject
{
    public string? Name { get; init; }
    public int? Sampler { get; init; }
    public int? Source { get; init; }
}

public sealed record GltfImage : GltfExtensibleObject
{
    public string? Name { get; init; }
    public string? Uri { get; init; }
    public string? MimeType { get; init; }
    public int? BufferView { get; init; }
}

public sealed record GltfSampler : GltfExtensibleObject
{
    public string? Name { get; init; }
    public int? MagFilter { get; init; }
    public int? MinFilter { get; init; }
    public int? WrapS { get; init; }
    public int? WrapT { get; init; }
}

public sealed record GltfBuffer : GltfExtensibleObject
{
    public string? Name { get; init; }
    public string? Uri { get; init; }
    public required int ByteLength { get; init; }
    public byte[]? Data { get; init; }
}

public sealed record GltfBufferView : GltfExtensibleObject
{
    public string? Name { get; init; }
    public required int Buffer { get; init; }
    public int ByteOffset { get; init; }
    public required int ByteLength { get; init; }
    public int? ByteStride { get; init; }
    public GltfBufferTarget? Target { get; init; }
}

public sealed record GltfAccessor : GltfExtensibleObject
{
    public string? Name { get; init; }
    public int? BufferView { get; init; }
    public int ByteOffset { get; init; }
    public required GltfComponentType ComponentType { get; init; }
    public bool Normalized { get; init; }
    public required int Count { get; init; }
    public required string Type { get; init; }
    public IReadOnlyList<double>? Max { get; init; }
    public IReadOnlyList<double>? Min { get; init; }
    public GltfAccessorSparse? Sparse { get; init; }
}

public sealed record GltfAccessorSparse : GltfExtensibleObject
{
    public required int Count { get; init; }
    public required GltfAccessorSparseIndices Indices { get; init; }
    public required GltfAccessorSparseValues Values { get; init; }
}

public sealed record GltfAccessorSparseIndices : GltfExtensibleObject
{
    public required int BufferView { get; init; }
    public int ByteOffset { get; init; }
    public required GltfComponentType ComponentType { get; init; }
}

public sealed record GltfAccessorSparseValues : GltfExtensibleObject
{
    public required int BufferView { get; init; }
    public int ByteOffset { get; init; }
}

public sealed record GltfAnimation : GltfExtensibleObject
{
    public string? Name { get; init; }
    public IReadOnlyList<GltfAnimationChannel> Channels { get; init; } = [];
    public IReadOnlyList<GltfAnimationSampler> Samplers { get; init; } = [];
}

public sealed record GltfAnimationChannel : GltfExtensibleObject
{
    public required int Sampler { get; init; }
    public required GltfAnimationChannelTarget Target { get; init; }
}

public sealed record GltfAnimationChannelTarget : GltfExtensibleObject
{
    public int? Node { get; init; }
    public required string Path { get; init; }
}

public sealed record GltfAnimationSampler : GltfExtensibleObject
{
    public required int Input { get; init; }
    public string? Interpolation { get; init; }
    public required int Output { get; init; }
}

public sealed record GltfCamera : GltfExtensibleObject
{
    public string? Name { get; init; }
    public required string Type { get; init; }
    public JsonObject? Perspective { get; init; }
    public JsonObject? Orthographic { get; init; }
}

/// <summary>In-memory representation of a glTF 2.0 / GLB document with bounds-checked binary accessors and full extension passthrough.</summary>
public sealed record GltfDocument : GltfExtensibleObject
{
    public required GltfAsset Asset { get; init; }
    public IReadOnlyList<string> ExtensionsUsed { get; init; } = [];
    public IReadOnlyList<string> ExtensionsRequired { get; init; } = [];
    public int? Scene { get; init; }
    public IReadOnlyList<GltfScene> Scenes { get; init; } = [];
    public IReadOnlyList<GltfNode> Nodes { get; init; } = [];
    public IReadOnlyList<GltfMesh> Meshes { get; init; } = [];
    public IReadOnlyList<GltfSkin> Skins { get; init; } = [];
    public IReadOnlyList<GltfMaterial> Materials { get; init; } = [];
    public IReadOnlyList<GltfTexture> Textures { get; init; } = [];
    public IReadOnlyList<GltfImage> Images { get; init; } = [];
    public IReadOnlyList<GltfSampler> Samplers { get; init; } = [];
    public IReadOnlyList<GltfAccessor> Accessors { get; init; } = [];
    public IReadOnlyList<GltfBufferView> BufferViews { get; init; } = [];
    public IReadOnlyList<GltfBuffer> Buffers { get; init; } = [];
    public IReadOnlyList<GltfAnimation> Animations { get; init; } = [];
    public IReadOnlyList<GltfCamera> Cameras { get; init; } = [];
    public IReadOnlyDictionary<string, JsonNode?> AdditionalProperties { get; init; } = EmptyExtensions;
    public IReadOnlyList<GltfGlbChunk> AdditionalGlbChunks { get; init; } = [];
    internal long EffectiveMaxLogicalAccessorBytes { get; init; } = GltfConstants.DefaultMaxLogicalAccessorBytes;
    internal long EffectiveMaxTotalLogicalAccessorBytes { get; init; } = GltfConstants.DefaultMaxTotalLogicalAccessorBytes;

    /// <summary>Validates structural references, alignment, and overflow-safe bufferView/accessor bounds.</summary>
    public void Validate(bool validateBufferBounds = true) =>
        GltfDocumentValidator.Validate(this, validateBufferBounds, EffectiveMaxLogicalAccessorBytes, EffectiveMaxTotalLogicalAccessorBytes);

    /// <summary>Returns a bounds-checked slice for the specified bufferView.</summary>
    public ReadOnlyMemory<byte> GetBufferViewSlice(int bufferViewIndex)
    {
        if ((uint)bufferViewIndex >= (uint)BufferViews.Count)
            throw new InvalidDataException($"glTF bufferView index {bufferViewIndex} is out of range [0, {BufferViews.Count}).");

        GltfBufferView view = BufferViews[bufferViewIndex];
        if ((uint)view.Buffer >= (uint)Buffers.Count)
            throw new InvalidDataException($"glTF bufferView[{bufferViewIndex}].buffer index {view.Buffer} is out of range [0, {Buffers.Count}).");

        GltfBuffer buffer = Buffers[view.Buffer];
        if (buffer.Data is null)
            throw new InvalidDataException($"glTF buffer[{view.Buffer}] has no loaded binary data.");

        long end = ValidateSliceRange(view.ByteOffset, view.ByteLength, buffer.ByteLength, $"bufferView[{bufferViewIndex}]");
        if (end > buffer.Data.Length)
            throw new InvalidDataException($"glTF bufferView[{bufferViewIndex}] end {end} exceeds loaded buffer[{view.Buffer}] length {buffer.Data.Length}.");

        return new ReadOnlyMemory<byte>(buffer.Data, view.ByteOffset, view.ByteLength);
    }

    /// <summary>Reads an accessor as tightly packed floating-point components (applying normalization and sparse overrides).</summary>
    public float[] ReadAccessorAsFloatArray(int accessorIndex)
    {
        GltfAccessor accessor = GetValidatedAccessor(accessorIndex);
        int componentCount = GltfConstants.GetComponentCount(accessor.Type);
        long totalComponents = checked((long)accessor.Count * componentCount);
        if (totalComponents > Array.MaxLength)
            throw new InvalidDataException($"glTF accessor[{accessorIndex}] component count {totalComponents} exceeds supported array size.");

        long expandedBytes = checked(totalComponents * sizeof(float));
        if (expandedBytes > EffectiveMaxLogicalAccessorBytes)
            throw new InvalidDataException($"glTF accessor[{accessorIndex}] logical expanded size ({expandedBytes} bytes) exceeds MaxLogicalAccessorBytes budget {EffectiveMaxLogicalAccessorBytes}.");

        ReadOnlyMemory<byte> viewMemory = default;
        int elementSize = 0;
        int stride = 0;
        bool hasBufferView = accessor.BufferView is int;
        if (accessor.BufferView is int viewIndex)
        {
            viewMemory = GetBufferViewSlice(viewIndex);
            GltfBufferView view = BufferViews[viewIndex];
            elementSize = GltfConstants.GetPackedElementByteSize(accessor.Type, accessor.ComponentType);
            stride = view.ByteStride ?? elementSize;
            ValidateAccessorSpan(accessor, view, elementSize, stride, $"accessor[{accessorIndex}]");
        }

        if (accessor.Sparse is { } sparseCheck)
        {
            _ = GetBufferViewSlice(sparseCheck.Indices.BufferView);
            _ = GetBufferViewSlice(sparseCheck.Values.BufferView);
        }

        float[] result = new float[(int)totalComponents];
        if (hasBufferView)
        {
            ReadOnlySpan<byte> viewBytes = viewMemory.Span;
            for (int i = 0; i < accessor.Count; i++)
            {
                int elementOffset = checked(accessor.ByteOffset + checked(i * stride));
                ReadElementAsFloats(
                    viewBytes.Slice(elementOffset, elementSize),
                    accessor.Type,
                    accessor.ComponentType,
                    accessor.Normalized,
                    result.AsSpan(checked(i * componentCount), componentCount));
            }
        }

        if (accessor.Sparse is { } sparse)
        {
            ApplySparseFloatOverrides(accessor, sparse, componentCount, result, $"accessor[{accessorIndex}]");
        }

        return result;
    }

    /// <summary>Reads an integer accessor as 32-bit signed integers (applying sparse overrides).</summary>
    public int[] ReadAccessorAsIntArray(int accessorIndex)
    {
        GltfAccessor accessor = GetValidatedAccessor(accessorIndex);
        if (accessor.ComponentType == GltfComponentType.Float || accessor.Normalized)
            throw new InvalidDataException($"glTF accessor[{accessorIndex}] cannot be read as unnormalized integers (componentType={accessor.ComponentType}, normalized={accessor.Normalized}).");

        int componentCount = GltfConstants.GetComponentCount(accessor.Type);
        long totalComponents = checked((long)accessor.Count * componentCount);
        if (totalComponents > Array.MaxLength)
            throw new InvalidDataException($"glTF accessor[{accessorIndex}] component count {totalComponents} exceeds supported array size.");

        long expandedBytes = checked(totalComponents * sizeof(int));
        if (expandedBytes > EffectiveMaxLogicalAccessorBytes)
            throw new InvalidDataException($"glTF accessor[{accessorIndex}] logical expanded size ({expandedBytes} bytes) exceeds MaxLogicalAccessorBytes budget {EffectiveMaxLogicalAccessorBytes}.");

        ReadOnlyMemory<byte> viewMemory = default;
        int elementSize = 0;
        int stride = 0;
        bool hasBufferView = accessor.BufferView is int;
        if (accessor.BufferView is int viewIndex)
        {
            viewMemory = GetBufferViewSlice(viewIndex);
            GltfBufferView view = BufferViews[viewIndex];
            elementSize = GltfConstants.GetPackedElementByteSize(accessor.Type, accessor.ComponentType);
            stride = view.ByteStride ?? elementSize;
            ValidateAccessorSpan(accessor, view, elementSize, stride, $"accessor[{accessorIndex}]");
        }

        if (accessor.Sparse is { } sparseCheck)
        {
            _ = GetBufferViewSlice(sparseCheck.Indices.BufferView);
            _ = GetBufferViewSlice(sparseCheck.Values.BufferView);
        }

        int[] result = new int[(int)totalComponents];
        if (hasBufferView)
        {
            ReadOnlySpan<byte> viewBytes = viewMemory.Span;
            for (int i = 0; i < accessor.Count; i++)
            {
                int elementOffset = checked(accessor.ByteOffset + checked(i * stride));
                ReadElementAsInts(
                    viewBytes.Slice(elementOffset, elementSize),
                    accessor.Type,
                    accessor.ComponentType,
                    result.AsSpan(checked(i * componentCount), componentCount));
            }
        }

        if (accessor.Sparse is { } sparse)
        {
            ApplySparseIntOverrides(accessor, sparse, componentCount, result, $"accessor[{accessorIndex}]");
        }

        return result;
    }

    private GltfAccessor GetValidatedAccessor(int accessorIndex)
    {
        if ((uint)accessorIndex >= (uint)Accessors.Count)
            throw new InvalidDataException($"glTF accessor index {accessorIndex} is out of range [0, {Accessors.Count}).");
        GltfAccessor accessor = Accessors[accessorIndex];
        GltfDocumentValidator.ValidateAccessor(this, accessorIndex, accessor, validateBufferBounds: true, EffectiveMaxLogicalAccessorBytes);
        return accessor;
    }

    private void ApplySparseFloatOverrides(
        GltfAccessor accessor,
        GltfAccessorSparse sparse,
        int componentCount,
        float[] destination,
        string path)
    {
        int[] indices = ReadSparseIndices(sparse, accessor.Count, path);
        ReadOnlySpan<byte> valuesBytes = GetBufferViewSlice(sparse.Values.BufferView).Span;
        int elementSize = GltfConstants.GetPackedElementByteSize(accessor.Type, accessor.ComponentType);

        for (int i = 0; i < sparse.Count; i++)
        {
            int targetIndex = indices[i];
            int valueOffset = checked(sparse.Values.ByteOffset + checked(i * elementSize));
            ReadElementAsFloats(
                valuesBytes.Slice(valueOffset, elementSize),
                accessor.Type,
                accessor.ComponentType,
                accessor.Normalized,
                destination.AsSpan(checked(targetIndex * componentCount), componentCount));
        }
    }

    private void ApplySparseIntOverrides(
        GltfAccessor accessor,
        GltfAccessorSparse sparse,
        int componentCount,
        int[] destination,
        string path)
    {
        int[] indices = ReadSparseIndices(sparse, accessor.Count, path);
        ReadOnlySpan<byte> valuesBytes = GetBufferViewSlice(sparse.Values.BufferView).Span;
        int elementSize = GltfConstants.GetPackedElementByteSize(accessor.Type, accessor.ComponentType);

        for (int i = 0; i < sparse.Count; i++)
        {
            int targetIndex = indices[i];
            int valueOffset = checked(sparse.Values.ByteOffset + checked(i * elementSize));
            ReadElementAsInts(
                valuesBytes.Slice(valueOffset, elementSize),
                accessor.Type,
                accessor.ComponentType,
                destination.AsSpan(checked(targetIndex * componentCount), componentCount));
        }
    }

    private int[] ReadSparseIndices(GltfAccessorSparse sparse, int accessorCount, string path)
    {
        ReadOnlySpan<byte> indexBytes = GetBufferViewSlice(sparse.Indices.BufferView).Span;
        int indexSize = GltfConstants.GetComponentByteSize(sparse.Indices.ComponentType);
        int[] indices = new int[sparse.Count];
        int previous = -1;

        for (int i = 0; i < sparse.Count; i++)
        {
            int offset = checked(sparse.Indices.ByteOffset + checked(i * indexSize));
            int index = ReadUnsignedIndex(indexBytes.Slice(offset, indexSize), sparse.Indices.ComponentType, path);
            if (index < 0 || index >= accessorCount)
                throw new InvalidDataException($"glTF {path}.sparse.indices[{i}] value {index} is out of range [0, {accessorCount}).");
            if (index <= previous)
                throw new InvalidDataException($"glTF {path}.sparse.indices must be strictly increasing (index {index} followed {previous}).");
            previous = index;
            indices[i] = index;
        }

        return indices;
    }

    private static int ReadUnsignedIndex(ReadOnlySpan<byte> slice, GltfComponentType componentType, string path)
    {
        switch (componentType)
        {
            case GltfComponentType.UnsignedByte:
                return slice[0];
            case GltfComponentType.UnsignedShort:
                return BinaryPrimitives.ReadUInt16LittleEndian(slice);
            case GltfComponentType.UnsignedInt:
                uint raw = BinaryPrimitives.ReadUInt32LittleEndian(slice);
                if (raw > int.MaxValue)
                    throw new InvalidDataException($"glTF {path}.sparse.indices value {raw} exceeds maximum supported Int32 index {int.MaxValue}.");
                return (int)raw;
            default:
                throw new InvalidDataException($"glTF {path} sparse index componentType {componentType} is invalid.");
        }
    }

    private static void ReadElementAsFloats(
        ReadOnlySpan<byte> elementBytes,
        string accessorType,
        GltfComponentType componentType,
        bool normalized,
        Span<float> destination)
    {
        int componentSize = GltfConstants.GetComponentByteSize(componentType);
        int colStride = GltfConstants.GetMatrixColumnStride(accessorType, componentType, out int columns, out int rows);
        if (colStride > 0)
        {
            int dstIndex = 0;
            for (int c = 0; c < columns; c++)
            {
                int colOffset = c * colStride;
                for (int r = 0; r < rows; r++)
                {
                    destination[dstIndex++] = ReadComponentAsFloat(
                        elementBytes.Slice(colOffset + (r * componentSize), componentSize),
                        componentType,
                        normalized);
                }
            }
            return;
        }

        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] = ReadComponentAsFloat(
                elementBytes.Slice(i * componentSize, componentSize),
                componentType,
                normalized);
        }
    }

    private static float ReadComponentAsFloat(ReadOnlySpan<byte> slice, GltfComponentType componentType, bool normalized) => componentType switch
    {
        GltfComponentType.Float => BinaryPrimitives.ReadSingleLittleEndian(slice),
        GltfComponentType.Byte => normalized ? Math.Max((sbyte)slice[0] / 127.0f, -1.0f) : (sbyte)slice[0],
        GltfComponentType.UnsignedByte => normalized ? slice[0] / 255.0f : slice[0],
        GltfComponentType.Short => normalized
            ? Math.Max(BinaryPrimitives.ReadInt16LittleEndian(slice) / 32767.0f, -1.0f)
            : BinaryPrimitives.ReadInt16LittleEndian(slice),
        GltfComponentType.UnsignedShort => normalized
            ? BinaryPrimitives.ReadUInt16LittleEndian(slice) / 65535.0f
            : BinaryPrimitives.ReadUInt16LittleEndian(slice),
        GltfComponentType.UnsignedInt => normalized
            ? (float)(BinaryPrimitives.ReadUInt32LittleEndian(slice) / 4294967295.0)
            : BinaryPrimitives.ReadUInt32LittleEndian(slice),
        _ => throw new InvalidDataException($"Unsupported componentType {componentType}."),
    };

    private static void ReadElementAsInts(
        ReadOnlySpan<byte> elementBytes,
        string accessorType,
        GltfComponentType componentType,
        Span<int> destination)
    {
        int componentSize = GltfConstants.GetComponentByteSize(componentType);
        int colStride = GltfConstants.GetMatrixColumnStride(accessorType, componentType, out int columns, out int rows);
        if (colStride > 0)
        {
            int dstIndex = 0;
            for (int c = 0; c < columns; c++)
            {
                int colOffset = c * colStride;
                for (int r = 0; r < rows; r++)
                {
                    destination[dstIndex++] = ReadComponentAsInt(
                        elementBytes.Slice(colOffset + (r * componentSize), componentSize),
                        componentType);
                }
            }
            return;
        }

        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] = ReadComponentAsInt(
                elementBytes.Slice(i * componentSize, componentSize),
                componentType);
        }
    }

    private static int ReadComponentAsInt(ReadOnlySpan<byte> slice, GltfComponentType componentType)
    {
        switch (componentType)
        {
            case GltfComponentType.Byte:
                return (sbyte)slice[0];
            case GltfComponentType.UnsignedByte:
                return slice[0];
            case GltfComponentType.Short:
                return BinaryPrimitives.ReadInt16LittleEndian(slice);
            case GltfComponentType.UnsignedShort:
                return BinaryPrimitives.ReadUInt16LittleEndian(slice);
            case GltfComponentType.UnsignedInt:
                uint raw = BinaryPrimitives.ReadUInt32LittleEndian(slice);
                if (raw > int.MaxValue)
                    throw new InvalidDataException($"glTF UNSIGNED_INT accessor component value {raw} exceeds Int32.MaxValue and cannot be read as signed 32-bit integer.");
                return (int)raw;
            default:
                throw new InvalidDataException($"ComponentType {componentType} cannot be read as integer.");
        }
    }

    internal static long ValidateSliceRange(int byteOffset, int byteLength, int containerLength, string path)
    {
        if (byteOffset < 0)
            throw new InvalidDataException($"glTF {path}.byteOffset ({byteOffset}) must be non-negative.");
        if (byteLength < 1)
            throw new InvalidDataException($"glTF {path}.byteLength ({byteLength}) must be positive.");
        if (containerLength < 0)
            throw new InvalidDataException($"glTF {path} target container length ({containerLength}) is invalid.");

        long end = (long)byteOffset + byteLength;
        if (end > containerLength)
            throw new InvalidDataException($"glTF {path} range [{byteOffset}, {end}) exceeds container byteLength {containerLength}.");

        return end;
    }

    internal static void ValidateAccessorSpan(
        GltfAccessor accessor,
        GltfBufferView view,
        int elementSize,
        int effectiveStride,
        string path)
    {
        long span;
        try
        {
            span = checked(((long)(accessor.Count - 1) * effectiveStride) + elementSize);
            long end = checked((long)accessor.ByteOffset + span);
            if (end > view.ByteLength)
                throw new InvalidDataException($"glTF {path} byte range [{accessor.ByteOffset}, {end}) exceeds bufferView.byteLength {view.ByteLength}.");
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"glTF {path} byte span calculation overflowed.", ex);
        }
    }
}

/// <summary>Single-owner structural and bounds validator shared by GltfReader, GltfWriter, and GltfDocument.</summary>
internal static class GltfDocumentValidator
{
    public static void Validate(
        GltfDocument document,
        bool validateBufferBounds,
        long maxLogicalAccessorBytes = GltfConstants.DefaultMaxLogicalAccessorBytes,
        long maxTotalLogicalAccessorBytes = GltfConstants.DefaultMaxTotalLogicalAccessorBytes)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Asset is null || string.IsNullOrWhiteSpace(document.Asset.Version))
            throw new InvalidDataException("glTF asset.version is required.");

        string[] versionParts = document.Asset.Version.Split('.');
        if (versionParts.Length < 2 || !int.TryParse(versionParts[0], out int major) || major != 2 || !int.TryParse(versionParts[1], out int minor) || minor < 0)
            throw new InvalidDataException($"Unsupported glTF asset.version '{document.Asset.Version}'; expected 2.x.");

        ValidateBuffers(document, validateBufferBounds);
        ValidateBufferViews(document, validateBufferBounds);
        long totalLogicalAccessorBytes = 0;
        for (int i = 0; i < document.Accessors.Count; i++)
        {
            long logicalBytes = ValidateAccessor(document, i, document.Accessors[i], validateBufferBounds, maxLogicalAccessorBytes);
            if (logicalBytes > 0)
            {
                try
                {
                    totalLogicalAccessorBytes = checked(totalLogicalAccessorBytes + logicalBytes);
                }
                catch (OverflowException ex)
                {
                    throw new InvalidDataException($"glTF total logical accessor size overflowed at accessors[{i}].", ex);
                }
                if (totalLogicalAccessorBytes > maxTotalLogicalAccessorBytes)
                    throw new InvalidDataException($"glTF total logical accessor size ({totalLogicalAccessorBytes} bytes) exceeds MaxTotalLogicalAccessorBytes budget {maxTotalLogicalAccessorBytes}.");
            }
        }

        ValidateImagesAndTextures(document);
        ValidateMaterials(document);
        ValidateMeshes(document);
        ValidateSkins(document);
        ValidateNodesAndScenes(document);
        ValidateAnimations(document);
        ValidateCameras(document);
    }

    private static void ValidateBuffers(GltfDocument document, bool validateBufferBounds)
    {
        for (int i = 0; i < document.Buffers.Count; i++)
        {
            GltfBuffer buffer = document.Buffers[i];
            if (buffer.ByteLength < 1)
                throw new InvalidDataException($"glTF buffers[{i}].byteLength ({buffer.ByteLength}) must be positive.");
            if (validateBufferBounds && buffer.Data is not null && buffer.Data.Length < buffer.ByteLength)
                throw new InvalidDataException($"glTF buffers[{i}] loaded data length {buffer.Data.Length} is smaller than declared byteLength {buffer.ByteLength}.");
        }
    }

    private static void ValidateBufferViews(GltfDocument document, bool validateBufferBounds)
    {
        for (int i = 0; i < document.BufferViews.Count; i++)
        {
            GltfBufferView view = document.BufferViews[i];
            if ((uint)view.Buffer >= (uint)document.Buffers.Count)
                throw new InvalidDataException($"glTF bufferViews[{i}].buffer index {view.Buffer} is out of range [0, {document.Buffers.Count}).");

            GltfBuffer buffer = document.Buffers[view.Buffer];
            long end = GltfDocument.ValidateSliceRange(view.ByteOffset, view.ByteLength, buffer.ByteLength, $"bufferViews[{i}]");
            if (validateBufferBounds && buffer.Data is not null && end > buffer.Data.Length)
                throw new InvalidDataException($"glTF bufferViews[{i}] end {end} exceeds loaded buffer[{view.Buffer}] length {buffer.Data.Length}.");

            if (view.ByteStride is int stride)
            {
                if (stride < 4 || stride > 252 || (stride % 4) != 0)
                    throw new InvalidDataException($"glTF bufferViews[{i}].byteStride ({stride}) must be a multiple of 4 in [4, 252].");
            }
        }
    }

    public static long ValidateAccessor(
        GltfDocument document,
        int index,
        GltfAccessor accessor,
        bool validateBufferBounds,
        long maxLogicalAccessorBytes = GltfConstants.DefaultMaxLogicalAccessorBytes)
    {
        string path = $"accessors[{index}]";
        if (accessor.Count < 1)
            throw new InvalidDataException($"glTF {path}.count ({accessor.Count}) must be positive.");
        if (accessor.ByteOffset < 0)
            throw new InvalidDataException($"glTF {path}.byteOffset ({accessor.ByteOffset}) must be non-negative.");

        int componentSize = GltfConstants.GetComponentByteSize(accessor.ComponentType);
        int componentCount = GltfConstants.GetComponentCount(accessor.Type);
        int elementSize = GltfConstants.GetPackedElementByteSize(accessor.Type, accessor.ComponentType);

        if (accessor.Normalized && (accessor.ComponentType == GltfComponentType.Float || accessor.ComponentType == GltfComponentType.UnsignedInt))
            throw new InvalidDataException($"glTF {path}.normalized is invalid for componentType {accessor.ComponentType}.");

        if (accessor.Min is not null)
        {
            if (accessor.Min.Count != componentCount)
                throw new InvalidDataException($"glTF {path}.min length {accessor.Min.Count} does not match component count {componentCount}.");
            ValidateFiniteDoubles(accessor.Min, $"{path}.min");
        }
        if (accessor.Max is not null)
        {
            if (accessor.Max.Count != componentCount)
                throw new InvalidDataException($"glTF {path}.max length {accessor.Max.Count} does not match component count {componentCount}.");
            ValidateFiniteDoubles(accessor.Max, $"{path}.max");
        }

        long logicalExpandedBytes = ComputeLogicalAccessorByteSize(accessor, componentCount, elementSize, path);
        if (logicalExpandedBytes > maxLogicalAccessorBytes)
            throw new InvalidDataException($"glTF {path} logical expanded size ({logicalExpandedBytes} bytes) exceeds MaxLogicalAccessorBytes budget {maxLogicalAccessorBytes}.");

        if (accessor.BufferView is int viewIndex)
        {
            if ((uint)viewIndex >= (uint)document.BufferViews.Count)
                throw new InvalidDataException($"glTF {path}.bufferView index {viewIndex} is out of range [0, {document.BufferViews.Count}).");

            GltfBufferView view = document.BufferViews[viewIndex];
            if ((accessor.ByteOffset % componentSize) != 0)
                throw new InvalidDataException($"glTF {path}.byteOffset ({accessor.ByteOffset}) is not aligned to component size {componentSize}.");

            long absoluteOffset;
            try
            {
                absoluteOffset = checked((long)view.ByteOffset + accessor.ByteOffset);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException($"glTF {path} absolute byteOffset overflowed.", ex);
            }

            if ((absoluteOffset % componentSize) != 0)
                throw new InvalidDataException($"glTF {path} absolute byteOffset ({absoluteOffset}) is not aligned to component size {componentSize}.");

            int effectiveStride = elementSize;
            if (view.ByteStride is int stride)
            {
                if (stride < elementSize)
                    throw new InvalidDataException($"glTF {path} bufferView.byteStride ({stride}) is smaller than element byte size {elementSize}.");
                if ((stride % componentSize) != 0)
                    throw new InvalidDataException($"glTF {path} bufferView.byteStride ({stride}) is not aligned to component size {componentSize}.");
                effectiveStride = stride;
            }

            if (validateBufferBounds)
                GltfDocument.ValidateAccessorSpan(accessor, view, elementSize, effectiveStride, path);
        }
        else
        {
            if (accessor.ByteOffset != 0)
                throw new InvalidDataException($"glTF {path}.byteOffset ({accessor.ByteOffset}) must be 0 when bufferView is omitted.");
        }

        if (accessor.Sparse is { } sparse)
        {
            ValidateSparse(document, accessor, sparse, componentSize, elementSize, path, validateBufferBounds);
        }

        return logicalExpandedBytes;
    }

    private static long ComputeLogicalAccessorByteSize(
        GltfAccessor accessor,
        int componentCount,
        int elementSize,
        string path)
    {
        try
        {
            long packedBytes = checked((long)accessor.Count * elementSize);
            long expandedWordBytes = checked((long)accessor.Count * componentCount * 4L);
            return Math.Max(packedBytes, expandedWordBytes);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"glTF {path} logical byte size calculation overflowed.", ex);
        }
    }

    private static void ValidateSparse(
        GltfDocument document,
        GltfAccessor accessor,
        GltfAccessorSparse sparse,
        int valueComponentSize,
        int elementSize,
        string path,
        bool validateBufferBounds)
    {
        if (sparse.Count < 1 || sparse.Count > accessor.Count)
            throw new InvalidDataException($"glTF {path}.sparse.count ({sparse.Count}) must be in [1, {accessor.Count}].");

        GltfAccessorSparseIndices idx = sparse.Indices;
        if (!GltfConstants.IsUnsignedIntegerComponentType(idx.ComponentType))
            throw new InvalidDataException($"glTF {path}.sparse.indices.componentType ({idx.ComponentType}) must be UNSIGNED_BYTE, UNSIGNED_SHORT, or UNSIGNED_INT.");
        if ((uint)idx.BufferView >= (uint)document.BufferViews.Count)
            throw new InvalidDataException($"glTF {path}.sparse.indices.bufferView ({idx.BufferView}) is out of range.");
        if (idx.ByteOffset < 0)
            throw new InvalidDataException($"glTF {path}.sparse.indices.byteOffset ({idx.ByteOffset}) must be non-negative.");

        GltfBufferView idxView = document.BufferViews[idx.BufferView];
        if (idxView.ByteStride is not null)
            throw new InvalidDataException($"glTF {path}.sparse.indices bufferView must not define byteStride.");
        int idxSize = GltfConstants.GetComponentByteSize(idx.ComponentType);
        if ((idx.ByteOffset % idxSize) != 0 || (((long)idxView.ByteOffset + idx.ByteOffset) % idxSize) != 0)
            throw new InvalidDataException($"glTF {path}.sparse.indices byteOffset is not aligned to {idxSize}.");

        if (validateBufferBounds)
        {
            try
            {
                long end = checked((long)idx.ByteOffset + checked((long)sparse.Count * idxSize));
                if (end > idxView.ByteLength)
                    throw new InvalidDataException($"glTF {path}.sparse.indices range [{idx.ByteOffset}, {end}) exceeds bufferView.byteLength {idxView.ByteLength}.");
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException($"glTF {path}.sparse.indices byte span overflowed.", ex);
            }
        }

        GltfAccessorSparseValues vals = sparse.Values;
        if ((uint)vals.BufferView >= (uint)document.BufferViews.Count)
            throw new InvalidDataException($"glTF {path}.sparse.values.bufferView ({vals.BufferView}) is out of range.");
        if (vals.ByteOffset < 0)
            throw new InvalidDataException($"glTF {path}.sparse.values.byteOffset ({vals.ByteOffset}) must be non-negative.");

        GltfBufferView valsView = document.BufferViews[vals.BufferView];
        if (valsView.ByteStride is not null)
            throw new InvalidDataException($"glTF {path}.sparse.values bufferView must not define byteStride.");
        if ((vals.ByteOffset % valueComponentSize) != 0 || (((long)valsView.ByteOffset + vals.ByteOffset) % valueComponentSize) != 0)
            throw new InvalidDataException($"glTF {path}.sparse.values byteOffset is not aligned to {valueComponentSize}.");

        if (validateBufferBounds)
        {
            try
            {
                long end = checked((long)vals.ByteOffset + checked((long)sparse.Count * elementSize));
                if (end > valsView.ByteLength)
                    throw new InvalidDataException($"glTF {path}.sparse.values range [{vals.ByteOffset}, {end}) exceeds bufferView.byteLength {valsView.ByteLength}.");
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException($"glTF {path}.sparse.values byte span overflowed.", ex);
            }
        }
    }

    private static void ValidateImagesAndTextures(GltfDocument document)
    {
        for (int i = 0; i < document.Images.Count; i++)
        {
            GltfImage image = document.Images[i];
            if (image.BufferView is int viewIndex)
            {
                if ((uint)viewIndex >= (uint)document.BufferViews.Count)
                    throw new InvalidDataException($"glTF images[{i}].bufferView index {viewIndex} is out of range.");
                if (string.IsNullOrWhiteSpace(image.MimeType))
                    throw new InvalidDataException($"glTF images[{i}].mimeType is required when bufferView is specified.");
            }
        }

        for (int i = 0; i < document.Textures.Count; i++)
        {
            GltfTexture texture = document.Textures[i];
            if (texture.Source is int src && (uint)src >= (uint)document.Images.Count)
                throw new InvalidDataException($"glTF textures[{i}].source index {src} is out of range.");
            if (texture.Sampler is int smp && (uint)smp >= (uint)document.Samplers.Count)
                throw new InvalidDataException($"glTF textures[{i}].sampler index {smp} is out of range.");
        }
    }

    private static void ValidateMaterials(GltfDocument document)
    {
        for (int i = 0; i < document.Materials.Count; i++)
        {
            GltfMaterial mat = document.Materials[i];
            if (mat.PbrMetallicRoughness is { } pbr)
            {
                ValidateFiniteFloats(pbr.BaseColorFactor, $"materials[{i}].pbrMetallicRoughness.baseColorFactor");
                ValidateFiniteFloat(pbr.MetallicFactor, $"materials[{i}].pbrMetallicRoughness.metallicFactor");
                ValidateFiniteFloat(pbr.RoughnessFactor, $"materials[{i}].pbrMetallicRoughness.roughnessFactor");
                ValidateTextureRef(document, pbr.BaseColorTexture?.Index, $"materials[{i}].pbrMetallicRoughness.baseColorTexture");
                ValidateTextureRef(document, pbr.MetallicRoughnessTexture?.Index, $"materials[{i}].pbrMetallicRoughness.metallicRoughnessTexture");
            }
            ValidateFiniteFloat(mat.NormalTexture?.Scale, $"materials[{i}].normalTexture.scale");
            ValidateFiniteFloat(mat.OcclusionTexture?.Strength, $"materials[{i}].occlusionTexture.strength");
            ValidateFiniteFloats(mat.EmissiveFactor, $"materials[{i}].emissiveFactor");
            ValidateFiniteFloat(mat.AlphaCutoff, $"materials[{i}].alphaCutoff");
            ValidateTextureRef(document, mat.NormalTexture?.Index, $"materials[{i}].normalTexture");
            ValidateTextureRef(document, mat.OcclusionTexture?.Index, $"materials[{i}].occlusionTexture");
            ValidateTextureRef(document, mat.EmissiveTexture?.Index, $"materials[{i}].emissiveTexture");
        }
    }

    private static void ValidateTextureRef(GltfDocument document, int? textureIndex, string path)
    {
        if (textureIndex is int idx && (uint)idx >= (uint)document.Textures.Count)
            throw new InvalidDataException($"glTF {path}.index ({idx}) is out of range [0, {document.Textures.Count}).");
    }

    private static void ValidateMeshes(GltfDocument document)
    {
        for (int i = 0; i < document.Meshes.Count; i++)
        {
            GltfMesh mesh = document.Meshes[i];
            ValidateFiniteFloats(mesh.Weights, $"meshes[{i}].weights");
            for (int p = 0; p < mesh.Primitives.Count; p++)
            {
                GltfMeshPrimitive prim = mesh.Primitives[p];
                if (prim.Attributes.Count == 0)
                    throw new InvalidDataException($"glTF meshes[{i}].primitives[{p}].attributes must not be empty.");

                foreach ((string attrName, int accIndex) in prim.Attributes)
                {
                    if ((uint)accIndex >= (uint)document.Accessors.Count)
                        throw new InvalidDataException($"glTF meshes[{i}].primitives[{p}].attributes['{attrName}'] accessor {accIndex} is out of range.");
                }

                if (prim.Indices is int indicesIdx)
                {
                    if ((uint)indicesIdx >= (uint)document.Accessors.Count)
                        throw new InvalidDataException($"glTF meshes[{i}].primitives[{p}].indices accessor {indicesIdx} is out of range.");
                    GltfAccessor idxAcc = document.Accessors[indicesIdx];
                    if (idxAcc.Type != GltfConstants.AccessorTypeScalar || !GltfConstants.IsUnsignedIntegerComponentType(idxAcc.ComponentType))
                        throw new InvalidDataException($"glTF meshes[{i}].primitives[{p}].indices accessor must be SCALAR unsigned integer.");
                }

                if (prim.Material is int matIdx && (uint)matIdx >= (uint)document.Materials.Count)
                    throw new InvalidDataException($"glTF meshes[{i}].primitives[{p}].material index {matIdx} is out of range.");

                for (int t = 0; t < prim.Targets.Count; t++)
                {
                    foreach ((string targetAttr, int targetAcc) in prim.Targets[t])
                    {
                        if ((uint)targetAcc >= (uint)document.Accessors.Count)
                            throw new InvalidDataException($"glTF meshes[{i}].primitives[{p}].targets[{t}]['{targetAttr}'] accessor {targetAcc} is out of range.");
                    }
                }
            }
        }
    }

    private static void ValidateSkins(GltfDocument document)
    {
        for (int i = 0; i < document.Skins.Count; i++)
        {
            GltfSkin skin = document.Skins[i];
            if (skin.Joints.Count == 0)
                throw new InvalidDataException($"glTF skins[{i}].joints must not be empty.");

            foreach (int joint in skin.Joints)
            {
                if ((uint)joint >= (uint)document.Nodes.Count)
                    throw new InvalidDataException($"glTF skins[{i}].joints contains out-of-range node index {joint}.");
            }

            if (skin.Skeleton is int skel && (uint)skel >= (uint)document.Nodes.Count)
                throw new InvalidDataException($"glTF skins[{i}].skeleton node index {skel} is out of range.");

            if (skin.InverseBindMatrices is int ibmIdx)
            {
                if ((uint)ibmIdx >= (uint)document.Accessors.Count)
                    throw new InvalidDataException($"glTF skins[{i}].inverseBindMatrices accessor {ibmIdx} is out of range.");
                GltfAccessor ibmAcc = document.Accessors[ibmIdx];
                if (ibmAcc.Type != GltfConstants.AccessorTypeMat4 || ibmAcc.ComponentType != GltfComponentType.Float || ibmAcc.Count < skin.Joints.Count)
                    throw new InvalidDataException($"glTF skins[{i}].inverseBindMatrices must be FLOAT MAT4 with count >= {skin.Joints.Count}.");
            }
        }
    }

    private static void ValidateNodesAndScenes(GltfDocument document)
    {
        int nodeCount = document.Nodes.Count;
        int[] parentCount = new int[nodeCount];

        for (int i = 0; i < nodeCount; i++)
        {
            GltfNode node = document.Nodes[i];
            if (node.Mesh is int meshIdx && (uint)meshIdx >= (uint)document.Meshes.Count)
                throw new InvalidDataException($"glTF nodes[{i}].mesh index {meshIdx} is out of range.");
            if (node.Skin is int skinIdx && (uint)skinIdx >= (uint)document.Skins.Count)
                throw new InvalidDataException($"glTF nodes[{i}].skin index {skinIdx} is out of range.");
            if (node.Camera is int camIdx && (uint)camIdx >= (uint)document.Cameras.Count)
                throw new InvalidDataException($"glTF nodes[{i}].camera index {camIdx} is out of range.");
            if (node.Matrix is not null && node.Matrix.Count != 16)
                throw new InvalidDataException($"glTF nodes[{i}].matrix must have 16 elements.");
            ValidateFiniteFloats(node.Matrix, $"nodes[{i}].matrix");
            if (node.Translation is not null && node.Translation.Count != 3)
                throw new InvalidDataException($"glTF nodes[{i}].translation must have 3 elements.");
            ValidateFiniteFloats(node.Translation, $"nodes[{i}].translation");
            if (node.Rotation is not null && node.Rotation.Count != 4)
                throw new InvalidDataException($"glTF nodes[{i}].rotation must have 4 elements.");
            ValidateFiniteFloats(node.Rotation, $"nodes[{i}].rotation");
            if (node.Scale is not null && node.Scale.Count != 3)
                throw new InvalidDataException($"glTF nodes[{i}].scale must have 3 elements.");
            ValidateFiniteFloats(node.Scale, $"nodes[{i}].scale");
            ValidateFiniteFloats(node.Weights, $"nodes[{i}].weights");
            if (node.Matrix is not null && (node.Translation is not null || node.Rotation is not null || node.Scale is not null))
                throw new InvalidDataException($"glTF nodes[{i}] cannot specify both matrix and TRS properties.");

            foreach (int child in node.Children)
            {
                if ((uint)child >= (uint)nodeCount)
                    throw new InvalidDataException($"glTF nodes[{i}].children contains out-of-range node index {child}.");
                parentCount[child]++;
                if (parentCount[child] > 1)
                    throw new InvalidDataException($"glTF node {child} has multiple parents.");
            }
        }

        // Cycle detection (3-color DFS: 0=unvisited, 1=visiting, 2=visited)
        byte[] state = new byte[nodeCount];
        Stack<(int Node, int NextChild)> stack = new();
        for (int start = 0; start < nodeCount; start++)
        {
            if (state[start] != 0) continue;
            state[start] = 1;
            stack.Push((start, 0));

            while (stack.Count > 0)
            {
                (int current, int nextChild) = stack.Pop();
                IReadOnlyList<int> children = document.Nodes[current].Children;
                if (nextChild < children.Count)
                {
                    stack.Push((current, nextChild + 1));
                    int child = children[nextChild];
                    if (state[child] == 1)
                        throw new InvalidDataException($"glTF node hierarchy contains a cycle involving node {child}.");
                    if (state[child] == 0)
                    {
                        state[child] = 1;
                        stack.Push((child, 0));
                    }
                }
                else
                {
                    state[current] = 2;
                }
            }
        }

        if (document.Scene is int defaultScene && (uint)defaultScene >= (uint)document.Scenes.Count)
            throw new InvalidDataException($"glTF scene index {defaultScene} is out of range [0, {document.Scenes.Count}).");

        for (int i = 0; i < document.Scenes.Count; i++)
        {
            foreach (int rootNode in document.Scenes[i].Nodes)
            {
                if ((uint)rootNode >= (uint)nodeCount)
                    throw new InvalidDataException($"glTF scenes[{i}].nodes contains out-of-range node index {rootNode}.");
            }
        }
    }

    private static void ValidateAnimations(GltfDocument document)
    {
        for (int i = 0; i < document.Animations.Count; i++)
        {
            GltfAnimation anim = document.Animations[i];
            for (int s = 0; s < anim.Samplers.Count; s++)
            {
                GltfAnimationSampler sampler = anim.Samplers[s];
                if ((uint)sampler.Input >= (uint)document.Accessors.Count)
                    throw new InvalidDataException($"glTF animations[{i}].samplers[{s}].input accessor {sampler.Input} is out of range.");
                if ((uint)sampler.Output >= (uint)document.Accessors.Count)
                    throw new InvalidDataException($"glTF animations[{i}].samplers[{s}].output accessor {sampler.Output} is out of range.");
            }

            for (int c = 0; c < anim.Channels.Count; c++)
            {
                GltfAnimationChannel channel = anim.Channels[c];
                if ((uint)channel.Sampler >= (uint)anim.Samplers.Count)
                    throw new InvalidDataException($"glTF animations[{i}].channels[{c}].sampler index {channel.Sampler} is out of range.");
                if (channel.Target.Node is int targetNode && (uint)targetNode >= (uint)document.Nodes.Count)
                    throw new InvalidDataException($"glTF animations[{i}].channels[{c}].target.node index {targetNode} is out of range.");
                if (string.IsNullOrWhiteSpace(channel.Target.Path))
                    throw new InvalidDataException($"glTF animations[{i}].channels[{c}].target.path is required.");
            }
        }
    }

    private static void ValidateCameras(GltfDocument document)
    {
        for (int i = 0; i < document.Cameras.Count; i++)
        {
            GltfCamera camera = document.Cameras[i];
            string path = $"cameras[{i}]";
            if (string.Equals(camera.Type, "perspective", StringComparison.Ordinal))
            {
                if (camera.Perspective is null)
                    throw new InvalidDataException($"glTF {path}.perspective is required when type is 'perspective'.");
                if (camera.Orthographic is not null)
                    throw new InvalidDataException($"glTF {path} cannot specify both perspective and orthographic properties.");

                float yfov = ReadRequiredFiniteCameraFloat(camera.Perspective, "yfov", $"{path}.perspective");
                if (yfov <= 0f)
                    throw new InvalidDataException($"glTF {path}.perspective.yfov ({yfov}) must be positive.");
                float znear = ReadRequiredFiniteCameraFloat(camera.Perspective, "znear", $"{path}.perspective");
                if (znear <= 0f)
                    throw new InvalidDataException($"glTF {path}.perspective.znear ({znear}) must be positive.");
                if (ReadOptionalFiniteCameraFloat(camera.Perspective, "aspectRatio", $"{path}.perspective") is float aspectRatio && aspectRatio <= 0f)
                    throw new InvalidDataException($"glTF {path}.perspective.aspectRatio ({aspectRatio}) must be positive.");
                if (ReadOptionalFiniteCameraFloat(camera.Perspective, "zfar", $"{path}.perspective") is float zfar && (zfar <= 0f || zfar <= znear))
                    throw new InvalidDataException($"glTF {path}.perspective.zfar ({zfar}) must be greater than znear ({znear}).");
            }
            else if (string.Equals(camera.Type, "orthographic", StringComparison.Ordinal))
            {
                if (camera.Orthographic is null)
                    throw new InvalidDataException($"glTF {path}.orthographic is required when type is 'orthographic'.");
                if (camera.Perspective is not null)
                    throw new InvalidDataException($"glTF {path} cannot specify both orthographic and perspective properties.");

                _ = ReadRequiredFiniteCameraFloat(camera.Orthographic, "xmag", $"{path}.orthographic");
                _ = ReadRequiredFiniteCameraFloat(camera.Orthographic, "ymag", $"{path}.orthographic");
                float znear = ReadRequiredFiniteCameraFloat(camera.Orthographic, "znear", $"{path}.orthographic");
                if (znear < 0f)
                    throw new InvalidDataException($"glTF {path}.orthographic.znear ({znear}) must be non-negative.");
                float zfar = ReadRequiredFiniteCameraFloat(camera.Orthographic, "zfar", $"{path}.orthographic");
                if (zfar <= 0f || zfar <= znear)
                    throw new InvalidDataException($"glTF {path}.orthographic.zfar ({zfar}) must be greater than znear ({znear}).");
            }
            else
            {
                throw new InvalidDataException($"glTF {path}.type '{camera.Type}' is invalid; expected 'perspective' or 'orthographic'.");
            }
        }
    }

    private static float ReadRequiredFiniteCameraFloat(JsonObject obj, string name, string path)
    {
        float? value = ReadOptionalFiniteCameraFloat(obj, name, path);
        if (value is null)
            throw new InvalidDataException($"Missing required glTF camera property '{path}.{name}'.");
        return value.Value;
    }

    private static float? ReadOptionalFiniteCameraFloat(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (!TryReadFiniteFloat(node, out float value))
            throw new InvalidDataException($"glTF '{path}.{name}' must be a finite 32-bit float.");
        return value;
    }

    internal static bool TryReadFiniteFloat(JsonNode? node, out float value)
    {
        value = default;
        if (node is not JsonValue val)
            return false;

        if (val.TryGetValue(out float f))
        {
            if (!float.IsFinite(f))
                return false;
            value = f;
            return true;
        }

        if (val.TryGetValue(out double d))
        {
            if (!double.IsFinite(d))
                return false;
            float converted = (float)d;
            if (!float.IsFinite(converted))
                return false;
            value = converted;
            return true;
        }

        if (val.TryGetValue(out int i)) { value = i; return true; }
        if (val.TryGetValue(out long l)) { value = l; return true; }
        if (val.TryGetValue(out decimal m))
        {
            float converted = (float)m;
            if (!float.IsFinite(converted))
                return false;
            value = converted;
            return true;
        }
        if (val.TryGetValue(out uint ui)) { value = ui; return true; }
        if (val.TryGetValue(out ulong ul)) { value = ul; return true; }
        if (val.TryGetValue(out short s)) { value = s; return true; }
        if (val.TryGetValue(out ushort us)) { value = us; return true; }
        if (val.TryGetValue(out sbyte sb)) { value = sb; return true; }
        if (val.TryGetValue(out byte b)) { value = b; return true; }
        if (val.TryGetValue(out JsonElement elem) && elem.ValueKind == JsonValueKind.Number && elem.TryGetDouble(out double ed) && double.IsFinite(ed))
        {
            float converted = (float)ed;
            if (!float.IsFinite(converted))
                return false;
            value = converted;
            return true;
        }

        return false;
    }

    internal static bool TryReadInt32(JsonNode? node, out int value)
    {
        value = default;
        if (node is not JsonValue val)
            return false;

        if (val.TryGetValue(out int i)) { value = i; return true; }
        if (val.TryGetValue(out long l) && l >= int.MinValue && l <= int.MaxValue) { value = (int)l; return true; }
        if (val.TryGetValue(out short s)) { value = s; return true; }
        if (val.TryGetValue(out ushort us)) { value = us; return true; }
        if (val.TryGetValue(out sbyte sb)) { value = sb; return true; }
        if (val.TryGetValue(out byte b)) { value = b; return true; }
        if (val.TryGetValue(out uint ui) && ui <= int.MaxValue) { value = (int)ui; return true; }
        if (val.TryGetValue(out ulong ul) && ul <= int.MaxValue) { value = (int)ul; return true; }
        if (val.TryGetValue(out JsonElement elem) && elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out int ei))
        {
            value = ei;
            return true;
        }

        return false;
    }

    private static void ValidateFiniteFloat(float? value, string path)
    {
        if (value is float f && !float.IsFinite(f))
            throw new InvalidDataException($"glTF '{path}' must be a finite 32-bit float.");
    }

    private static void ValidateFiniteFloats(IReadOnlyList<float>? values, string path)
    {
        if (values is null)
            return;
        for (int i = 0; i < values.Count; i++)
        {
            if (!float.IsFinite(values[i]))
                throw new InvalidDataException($"glTF '{path}[{i}]' must be a finite 32-bit float.");
        }
    }

    private static void ValidateFiniteDoubles(IReadOnlyList<double> values, string path)
    {
        for (int i = 0; i < values.Count; i++)
        {
            if (!double.IsFinite(values[i]))
                throw new InvalidDataException($"glTF '{path}[{i}]' must be a finite number.");
        }
    }
}
