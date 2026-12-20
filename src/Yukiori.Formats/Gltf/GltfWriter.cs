// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yukiori.Formats.Gltf;

/// <summary>Self-contained BCL writer for glTF 2.0 JSON and GLB containers with full extension/extras passthrough.</summary>
public static class GltfWriter
{
    /// <summary>Writes <paramref name="document"/> to <paramref name="stream"/> without closing it.</summary>
    public static void Write(Stream stream, GltfDocument document, GltfWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(document);
        options ??= new GltfWriteOptions();
        options.Validate();

        if (options.ValidateBeforeWrite)
            document.Validate(validateBufferBounds: true);

        if (options.Format == GltfContainerFormat.Glb)
            WriteGlbCore(stream, document, options);
        else
            WriteJsonCore(stream, document, options);
    }

    /// <summary>Serializes <paramref name="document"/> to a byte array using the configured container format.</summary>
    public static byte[] ToBytes(GltfDocument document, GltfWriteOptions? options = null)
    {
        using MemoryStream memory = new();
        Write(memory, document, options);
        return memory.ToArray();
    }

    /// <summary>Writes <paramref name="document"/> as a GLB 2.0 binary container without closing <paramref name="stream"/>.</summary>
    public static void WriteGlb(Stream stream, GltfDocument document, GltfWriteOptions? options = null) =>
        Write(stream, document, (options ?? new GltfWriteOptions()) with { Format = GltfContainerFormat.Glb });

    /// <summary>Serializes <paramref name="document"/> to GLB 2.0 bytes.</summary>
    public static byte[] ToGlbBytes(GltfDocument document, GltfWriteOptions? options = null) =>
        ToBytes(document, (options ?? new GltfWriteOptions()) with { Format = GltfContainerFormat.Glb });

    /// <summary>Writes <paramref name="document"/> as standalone glTF 2.0 JSON without closing <paramref name="stream"/>.</summary>
    public static void WriteJson(Stream stream, GltfDocument document, GltfWriteOptions? options = null) =>
        Write(stream, document, (options ?? new GltfWriteOptions()) with { Format = GltfContainerFormat.Json });

    /// <summary>Serializes <paramref name="document"/> to standalone glTF 2.0 UTF-8 JSON bytes.</summary>
    public static byte[] ToJsonBytes(GltfDocument document, GltfWriteOptions? options = null) =>
        ToBytes(document, (options ?? new GltfWriteOptions()) with { Format = GltfContainerFormat.Json });

    /// <summary>Writes <paramref name="document"/> to a file on disk.</summary>
    public static void WriteFile(string path, GltfDocument document, GltfWriteOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string destination = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                Write(output, document, options);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        catch
        {
            // Preserve the original validation, write or publication failure.
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void WriteJsonCore(Stream stream, GltfDocument document, GltfWriteOptions options)
    {
        JsonObject root = BuildRootJson(document, isGlb: false, options.EmbedBinaryAsDataUri);
        byte[] jsonBytes = SerializeJsonUtf8(root, options.WriteIndented);
        if (jsonBytes.Length > options.MaxOutputBytes)
            throw new InvalidDataException($"Serialized glTF JSON size {jsonBytes.Length} exceeds MaxOutputBytes budget {options.MaxOutputBytes}.");

        stream.Write(jsonBytes, 0, jsonBytes.Length);
    }

    private static void WriteGlbCore(Stream stream, GltfDocument document, GltfWriteOptions options)
    {
        JsonObject root = BuildRootJson(document, isGlb: true, embedBinaryAsDataUri: options.EmbedBinaryAsDataUri);
        byte[] jsonBytes = SerializeJsonUtf8(root, writeIndented: false);
        int jsonPadding = GetPadding4(jsonBytes.Length);
        long jsonChunkLength = checked((long)jsonBytes.Length + jsonPadding);

        byte[]? binData = null;
        int binByteLength = 0;
        int binPadding = 0;
        long binChunkLength = 0;
        bool hasBinChunk = false;

        if (document.Buffers.Count > 0 && document.Buffers[0].Uri is null)
        {
            GltfBuffer primary = document.Buffers[0];
            if (primary.Data is null)
                throw new InvalidDataException("GLB buffer[0] has no URI and no binary data to emit as a BIN chunk.");
            if (primary.Data.Length < primary.ByteLength)
                throw new InvalidDataException($"GLB buffer[0] data length {primary.Data.Length} is smaller than byteLength {primary.ByteLength}.");

            binData = primary.Data;
            binByteLength = primary.ByteLength;
            binPadding = GetPadding4(binByteLength);
            binChunkLength = checked((long)binByteLength + binPadding);
            hasBinChunk = true;
        }

        long totalLength = GltfConstants.GlbHeaderLength;
        try
        {
            totalLength = checked(totalLength + GltfConstants.GlbChunkHeaderLength + jsonChunkLength);
            if (hasBinChunk)
                totalLength = checked(totalLength + GltfConstants.GlbChunkHeaderLength + binChunkLength);

            foreach (GltfGlbChunk extraChunk in document.AdditionalGlbChunks)
            {
                if (extraChunk.ChunkType == GltfConstants.GlbJsonChunkType || extraChunk.ChunkType == GltfConstants.GlbBinChunkType)
                    throw new InvalidDataException($"Additional GLB chunk cannot reuse reserved chunk type 0x{extraChunk.ChunkType:X8}.");
                if ((extraChunk.Data.Length % 4) != 0)
                    throw new InvalidDataException($"Additional GLB chunk 0x{extraChunk.ChunkType:X8} length {extraChunk.Data.Length} must be 4-byte aligned.");
                totalLength = checked(totalLength + GltfConstants.GlbChunkHeaderLength + extraChunk.Data.Length);
            }
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("GLB total output length calculation overflowed.", ex);
        }

        if (totalLength > uint.MaxValue)
            throw new InvalidDataException($"GLB total length {totalLength} exceeds 32-bit GLB container limit.");
        if (totalLength > options.MaxOutputBytes)
            throw new InvalidDataException($"GLB output length {totalLength} exceeds MaxOutputBytes budget {options.MaxOutputBytes}.");

        Span<byte> header = stackalloc byte[GltfConstants.GlbHeaderLength];
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], GltfConstants.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], GltfConstants.GlbVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], (uint)totalLength);
        stream.Write(header);

        WriteChunkHeader(stream, (uint)jsonChunkLength, GltfConstants.GlbJsonChunkType);
        stream.Write(jsonBytes, 0, jsonBytes.Length);
        WritePaddingBytes(stream, jsonPadding, 0x20); // JSON chunk padded with ASCII space per glTF 2.0 spec.

        if (hasBinChunk && binData is not null)
        {
            WriteChunkHeader(stream, (uint)binChunkLength, GltfConstants.GlbBinChunkType);
            stream.Write(binData, 0, binByteLength);
            WritePaddingBytes(stream, binPadding, 0x00); // BIN chunk padded with zero bytes per glTF 2.0 spec.
        }

        foreach (GltfGlbChunk extraChunk in document.AdditionalGlbChunks)
        {
            WriteChunkHeader(stream, (uint)extraChunk.Data.Length, extraChunk.ChunkType);
            stream.Write(extraChunk.Data, 0, extraChunk.Data.Length);
        }
    }

    private static void WriteChunkHeader(Stream stream, uint chunkLength, uint chunkType)
    {
        Span<byte> header = stackalloc byte[GltfConstants.GlbChunkHeaderLength];
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], chunkLength);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], chunkType);
        stream.Write(header);
    }

    private static void WritePaddingBytes(Stream stream, int count, byte fillByte)
    {
        if (count == 0)
            return;
        Span<byte> pad = stackalloc byte[3];
        pad[..count].Fill(fillByte);
        stream.Write(pad[..count]);
    }

    private static int GetPadding4(int length) => (4 - (length % 4)) % 4;

    private static byte[] SerializeJsonUtf8(JsonObject root, bool writeIndented)
    {
        JsonWriterOptions writerOptions = new()
        {
            Indented = writeIndented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        using MemoryStream memory = new();
        using (Utf8JsonWriter writer = new(memory, writerOptions))
        {
            root.WriteTo(writer);
        }
        return memory.ToArray();
    }

    private static JsonObject BuildRootJson(GltfDocument doc, bool isGlb, bool embedBinaryAsDataUri)
    {
        JsonObject root = new();
        root["asset"] = BuildAsset(doc.Asset);
        AddOptionalStringArray(root, "extensionsUsed", doc.ExtensionsUsed);
        AddOptionalStringArray(root, "extensionsRequired", doc.ExtensionsRequired);
        AddOptionalInt(root, "scene", doc.Scene);
        AddOptionalObjectArray(root, "scenes", doc.Scenes, BuildScene);
        AddOptionalObjectArray(root, "nodes", doc.Nodes, BuildNode);
        AddOptionalObjectArray(root, "meshes", doc.Meshes, BuildMesh);
        AddOptionalObjectArray(root, "skins", doc.Skins, BuildSkin);
        AddOptionalObjectArray(root, "materials", doc.Materials, BuildMaterial);
        AddOptionalObjectArray(root, "textures", doc.Textures, BuildTexture);
        AddOptionalObjectArray(root, "images", doc.Images, BuildImage);
        AddOptionalObjectArray(root, "samplers", doc.Samplers, BuildSampler);
        AddOptionalObjectArray(root, "accessors", doc.Accessors, BuildAccessor);
        AddOptionalObjectArray(root, "bufferViews", doc.BufferViews, BuildBufferView);
        if (doc.Buffers.Count > 0)
        {
            JsonArray arr = new();
            for (int i = 0; i < doc.Buffers.Count; i++)
                arr.Add(BuildBuffer(doc.Buffers[i], isGlb && i == 0, embedBinaryAsDataUri));
            root["buffers"] = arr;
        }
        AddOptionalObjectArray(root, "animations", doc.Animations, BuildAnimation);
        AddOptionalObjectArray(root, "cameras", doc.Cameras, BuildCamera);
        AddExtensibleFields(root, doc);

        foreach ((string key, JsonNode? val) in doc.AdditionalProperties)
        {
            if (!root.ContainsKey(key))
                root[key] = val?.DeepClone();
        }

        return root;
    }

    private static JsonObject BuildAsset(GltfAsset asset)
    {
        JsonObject obj = new() { ["version"] = asset.Version };
        AddOptionalString(obj, "minVersion", asset.MinVersion);
        AddOptionalString(obj, "generator", asset.Generator);
        AddOptionalString(obj, "copyright", asset.Copyright);
        AddExtensibleFields(obj, asset);
        return obj;
    }

    private static JsonObject BuildScene(GltfScene scene)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", scene.Name);
        AddOptionalIntArray(obj, "nodes", scene.Nodes);
        AddExtensibleFields(obj, scene);
        return obj;
    }

    private static JsonObject BuildNode(GltfNode node)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", node.Name);
        AddOptionalInt(obj, "camera", node.Camera);
        AddOptionalIntArray(obj, "children", node.Children);
        AddOptionalInt(obj, "skin", node.Skin);
        AddOptionalFloatArray(obj, "matrix", node.Matrix);
        AddOptionalInt(obj, "mesh", node.Mesh);
        AddOptionalFloatArray(obj, "rotation", node.Rotation);
        AddOptionalFloatArray(obj, "scale", node.Scale);
        AddOptionalFloatArray(obj, "translation", node.Translation);
        AddOptionalFloatArray(obj, "weights", node.Weights);
        AddExtensibleFields(obj, node);
        return obj;
    }

    private static JsonObject BuildMesh(GltfMesh mesh)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", mesh.Name);
        JsonArray prims = new();
        foreach (GltfMeshPrimitive prim in mesh.Primitives)
            prims.Add(BuildPrimitive(prim));
        obj["primitives"] = prims;
        AddOptionalFloatArray(obj, "weights", mesh.Weights);
        AddExtensibleFields(obj, mesh);
        return obj;
    }

    private static JsonObject BuildPrimitive(GltfMeshPrimitive prim)
    {
        JsonObject obj = new();
        JsonObject attrs = new();
        foreach ((string k, int v) in prim.Attributes)
            attrs[k] = v;
        obj["attributes"] = attrs;
        AddOptionalInt(obj, "indices", prim.Indices);
        AddOptionalInt(obj, "material", prim.Material);
        if (prim.Mode != GltfPrimitiveMode.Triangles)
            obj["mode"] = (int)prim.Mode;

        if (prim.Targets.Count > 0)
        {
            JsonArray targets = new();
            foreach (IReadOnlyDictionary<string, int> target in prim.Targets)
            {
                JsonObject tObj = new();
                foreach ((string k, int v) in target)
                    tObj[k] = v;
                targets.Add(tObj);
            }
            obj["targets"] = targets;
        }

        AddExtensibleFields(obj, prim);
        return obj;
    }

    private static JsonObject BuildSkin(GltfSkin skin)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", skin.Name);
        AddOptionalInt(obj, "inverseBindMatrices", skin.InverseBindMatrices);
        AddOptionalInt(obj, "skeleton", skin.Skeleton);
        AddOptionalIntArray(obj, "joints", skin.Joints);
        AddExtensibleFields(obj, skin);
        return obj;
    }

    private static JsonObject BuildMaterial(GltfMaterial mat)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", mat.Name);
        if (mat.PbrMetallicRoughness is { } pbr)
            obj["pbrMetallicRoughness"] = BuildPbr(pbr);
        if (mat.NormalTexture is { } norm)
            obj["normalTexture"] = BuildNormalTexture(norm);
        if (mat.OcclusionTexture is { } occ)
            obj["occlusionTexture"] = BuildOcclusionTexture(occ);
        if (mat.EmissiveTexture is { } emi)
            obj["emissiveTexture"] = BuildTextureInfo(emi);
        AddOptionalFloatArray(obj, "emissiveFactor", mat.EmissiveFactor);
        AddOptionalString(obj, "alphaMode", mat.AlphaMode);
        if (mat.AlphaCutoff is float cutoff)
            obj["alphaCutoff"] = cutoff;
        if (mat.DoubleSided is bool ds)
            obj["doubleSided"] = ds;
        AddExtensibleFields(obj, mat);
        return obj;
    }

    private static JsonObject BuildPbr(GltfPbrMetallicRoughness pbr)
    {
        JsonObject obj = new();
        AddOptionalFloatArray(obj, "baseColorFactor", pbr.BaseColorFactor);
        if (pbr.BaseColorTexture is { } bct)
            obj["baseColorTexture"] = BuildTextureInfo(bct);
        if (pbr.MetallicFactor is float mf)
            obj["metallicFactor"] = mf;
        if (pbr.RoughnessFactor is float rf)
            obj["roughnessFactor"] = rf;
        if (pbr.MetallicRoughnessTexture is { } mrt)
            obj["metallicRoughnessTexture"] = BuildTextureInfo(mrt);
        AddExtensibleFields(obj, pbr);
        return obj;
    }

    private static JsonObject BuildTextureInfo(GltfTextureInfo info)
    {
        JsonObject obj = new() { ["index"] = info.Index };
        AddOptionalInt(obj, "texCoord", info.TexCoord);
        AddExtensibleFields(obj, info);
        return obj;
    }

    private static JsonObject BuildNormalTexture(GltfNormalTextureInfo info)
    {
        JsonObject obj = new() { ["index"] = info.Index };
        AddOptionalInt(obj, "texCoord", info.TexCoord);
        if (info.Scale is float scale)
            obj["scale"] = scale;
        AddExtensibleFields(obj, info);
        return obj;
    }

    private static JsonObject BuildOcclusionTexture(GltfOcclusionTextureInfo info)
    {
        JsonObject obj = new() { ["index"] = info.Index };
        AddOptionalInt(obj, "texCoord", info.TexCoord);
        if (info.Strength is float strength)
            obj["strength"] = strength;
        AddExtensibleFields(obj, info);
        return obj;
    }

    private static JsonObject BuildTexture(GltfTexture texture)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", texture.Name);
        AddOptionalInt(obj, "sampler", texture.Sampler);
        AddOptionalInt(obj, "source", texture.Source);
        AddExtensibleFields(obj, texture);
        return obj;
    }

    private static JsonObject BuildImage(GltfImage image)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", image.Name);
        AddOptionalString(obj, "uri", image.Uri);
        AddOptionalString(obj, "mimeType", image.MimeType);
        AddOptionalInt(obj, "bufferView", image.BufferView);
        AddExtensibleFields(obj, image);
        return obj;
    }

    private static JsonObject BuildSampler(GltfSampler sampler)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", sampler.Name);
        AddOptionalInt(obj, "magFilter", sampler.MagFilter);
        AddOptionalInt(obj, "minFilter", sampler.MinFilter);
        AddOptionalInt(obj, "wrapS", sampler.WrapS);
        AddOptionalInt(obj, "wrapT", sampler.WrapT);
        AddExtensibleFields(obj, sampler);
        return obj;
    }

    private static JsonObject BuildAccessor(GltfAccessor accessor)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", accessor.Name);
        AddOptionalInt(obj, "bufferView", accessor.BufferView);
        if (accessor.ByteOffset != 0)
            obj["byteOffset"] = accessor.ByteOffset;
        obj["componentType"] = (int)accessor.ComponentType;
        if (accessor.Normalized)
            obj["normalized"] = true;
        obj["count"] = accessor.Count;
        obj["type"] = accessor.Type;
        AddOptionalDoubleArray(obj, "max", accessor.Max);
        AddOptionalDoubleArray(obj, "min", accessor.Min);
        if (accessor.Sparse is { } sparse)
        {
            JsonObject idxObj = new()
            {
                ["bufferView"] = sparse.Indices.BufferView,
                ["componentType"] = (int)sparse.Indices.ComponentType,
            };
            if (sparse.Indices.ByteOffset != 0)
                idxObj["byteOffset"] = sparse.Indices.ByteOffset;
            AddExtensibleFields(idxObj, sparse.Indices);

            JsonObject valObj = new()
            {
                ["bufferView"] = sparse.Values.BufferView,
            };
            if (sparse.Values.ByteOffset != 0)
                valObj["byteOffset"] = sparse.Values.ByteOffset;
            AddExtensibleFields(valObj, sparse.Values);

            JsonObject sparseObj = new()
            {
                ["count"] = sparse.Count,
                ["indices"] = idxObj,
                ["values"] = valObj,
            };
            AddExtensibleFields(sparseObj, sparse);
            obj["sparse"] = sparseObj;
        }
        AddExtensibleFields(obj, accessor);
        return obj;
    }

    private static JsonObject BuildBufferView(GltfBufferView view)
    {
        JsonObject obj = new() { ["buffer"] = view.Buffer };
        AddOptionalString(obj, "name", view.Name);
        if (view.ByteOffset != 0)
            obj["byteOffset"] = view.ByteOffset;
        obj["byteLength"] = view.ByteLength;
        AddOptionalInt(obj, "byteStride", view.ByteStride);
        if (view.Target is GltfBufferTarget target)
            obj["target"] = (int)target;
        AddExtensibleFields(obj, view);
        return obj;
    }

    private static JsonObject BuildBuffer(GltfBuffer buffer, bool isPrimaryGlbBuffer, bool embedBinaryAsDataUri)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", buffer.Name);

        string? uri = buffer.Uri;
        if (uri is not null && string.IsNullOrWhiteSpace(uri))
            throw new InvalidDataException("A glTF buffer URI cannot be blank.");
        if (uri is null && !isPrimaryGlbBuffer)
        {
            if (!embedBinaryAsDataUri || buffer.Data is null)
                throw new InvalidDataException("A buffer outside the GLB BIN chunk requires a URI or binary data with embedding enabled.");
            if (buffer.Data.Length < buffer.ByteLength)
                throw new InvalidDataException($"glTF buffer data length {buffer.Data.Length} is smaller than byteLength {buffer.ByteLength}.");
            uri = "data:application/octet-stream;base64," + Convert.ToBase64String(buffer.Data, 0, buffer.ByteLength);
        }

        AddOptionalString(obj, "uri", uri);
        obj["byteLength"] = buffer.ByteLength;
        AddExtensibleFields(obj, buffer);
        return obj;
    }

    private static JsonObject BuildAnimation(GltfAnimation anim)
    {
        JsonObject obj = new();
        AddOptionalString(obj, "name", anim.Name);
        JsonArray channels = new();
        foreach (GltfAnimationChannel ch in anim.Channels)
        {
            JsonObject targetObj = new() { ["path"] = ch.Target.Path };
            AddOptionalInt(targetObj, "node", ch.Target.Node);
            AddExtensibleFields(targetObj, ch.Target);

            JsonObject chObj = new()
            {
                ["sampler"] = ch.Sampler,
                ["target"] = targetObj,
            };
            AddExtensibleFields(chObj, ch);
            channels.Add(chObj);
        }
        obj["channels"] = channels;

        JsonArray samplers = new();
        foreach (GltfAnimationSampler sp in anim.Samplers)
        {
            JsonObject spObj = new()
            {
                ["input"] = sp.Input,
                ["output"] = sp.Output,
            };
            AddOptionalString(spObj, "interpolation", sp.Interpolation);
            AddExtensibleFields(spObj, sp);
            samplers.Add(spObj);
        }
        obj["samplers"] = samplers;
        AddExtensibleFields(obj, anim);
        return obj;
    }

    private static JsonObject BuildCamera(GltfCamera camera)
    {
        JsonObject obj = new() { ["type"] = camera.Type };
        AddOptionalString(obj, "name", camera.Name);
        if (camera.Perspective is not null)
            obj["perspective"] = camera.Perspective.DeepClone();
        if (camera.Orthographic is not null)
            obj["orthographic"] = camera.Orthographic.DeepClone();
        AddExtensibleFields(obj, camera);
        return obj;
    }

    private static void AddExtensibleFields(JsonObject target, GltfExtensibleObject source)
    {
        if (source.Extensions.Count > 0)
        {
            JsonObject extObj = new();
            foreach ((string key, JsonNode? val) in source.Extensions)
                extObj[key] = val?.DeepClone();
            target["extensions"] = extObj;
        }
        if (source.Extras is not null)
            target["extras"] = source.Extras.DeepClone();
    }

    private static void AddOptionalString(JsonObject obj, string name, string? value)
    {
        if (value is not null)
            obj[name] = value;
    }

    private static void AddOptionalInt(JsonObject obj, string name, int? value)
    {
        if (value is int v)
            obj[name] = v;
    }

    private static void AddOptionalStringArray(JsonObject obj, string name, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
            return;
        JsonArray arr = new();
        foreach (string s in values)
            arr.Add(s);
        obj[name] = arr;
    }

    private static void AddOptionalIntArray(JsonObject obj, string name, IReadOnlyList<int> values)
    {
        if (values.Count == 0)
            return;
        JsonArray arr = new();
        foreach (int v in values)
            arr.Add(v);
        obj[name] = arr;
    }

    private static void AddOptionalFloatArray(JsonObject obj, string name, IReadOnlyList<float>? values)
    {
        if (values is null || values.Count == 0)
            return;
        JsonArray arr = new();
        foreach (float v in values)
            arr.Add(v);
        obj[name] = arr;
    }

    private static void AddOptionalDoubleArray(JsonObject obj, string name, IReadOnlyList<double>? values)
    {
        if (values is null || values.Count == 0)
            return;
        JsonArray arr = new();
        foreach (double v in values)
            arr.Add(v);
        obj[name] = arr;
    }

    private static void AddOptionalObjectArray<T>(JsonObject obj, string name, IReadOnlyList<T> items, Func<T, JsonObject> builder)
    {
        if (items.Count == 0)
            return;
        JsonArray arr = new();
        foreach (T item in items)
            arr.Add(builder(item));
        obj[name] = arr;
    }
}
