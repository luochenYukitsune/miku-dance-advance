// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text;
using Yukiori.Formats.Interchange;

namespace Yukiori.Formats.Fbx;

/// <summary>Reads a bounded, static FBX mesh without following external references.</summary>
public static class FbxReader
{
    /// <summary>Reads from the current position to EOF. Never closes the input stream.</summary>
    public static FbxDocument Read(Stream input, int maxInputBytes = FbxBinary.MaxBytes)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (maxInputBytes is <= 0 or > FbxBinary.MaxBytes)
            throw new ArgumentOutOfRangeException(nameof(maxInputBytes));
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int n;
        while ((n = input.Read(chunk, 0, Math.Min(chunk.Length, maxInputBytes + 1 - (int)buffer.Length))) != 0)
        {
            if (buffer.Length + n > maxInputBytes) throw new InvalidDataException("FBX input budget exceeded.");
            buffer.Write(chunk, 0, n);
        }
        byte[] bytes = buffer.ToArray();
        try
        {
            var (version, root) = FbxBinary.Read(bytes);
            return Decode(root, version, bytes);
        }
        catch (Exception ex) when (ex is EndOfStreamException or DecoderFallbackException)
        {
            throw new InvalidDataException("Truncated or invalid binary FBX.", ex);
        }
    }

    private static FbxDocument Decode(FbxNode root, int version, byte[] bytes)
    {
        root.Only("FBXHeaderExtension", "FileId", "CreationTime", "Creator", "GlobalSettings",
            "Documents", "Definitions", "Objects", "Connections");
        if (root.One("FBXHeaderExtension").One("FBXVersion").Value<int>() != version)
            throw new InvalidDataException("Inconsistent FBX version.");
        ValidateAxes(root.One("GlobalSettings"));

        // A template can supply transforms or material defaults absent from the object itself.
        if (root.Children.Any(n => n.Name == "Definitions"))
        {
            var definitions = root.One("Definitions");
            definitions.Only("Version", "Count", "ObjectType");
            foreach (var type in definitions.Children.Where(n => n.Name == "ObjectType"))
                type.Only("Count");
        }

        var objects = root.One("Objects");
        objects.Only("Geometry", "Model", "Material");
        var geometry = objects.One("Geometry");
        var model = objects.One("Model");
        model.Only("Version", "Properties70", "Shading", "Culling");
        if (model.Children.Any(c => c.Name == "Shading") && !model.One("Shading").Value<bool>())
            throw new NotSupportedException("Unshaded FBX models are unsupported.");
        string name = Name(model, "Mesh");
        if (Name(geometry, "Mesh") != name) throw new NotSupportedException("Separate FBX geometry names.");
        if (model.Children.Any(c => c.Name == "Culling") && model.One("Culling").Value<string>() != "CullingOff")
            throw new NotSupportedException("FBX model culling is unsupported.");

        var user = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, p) in Properties(model))
        {
            if (user.Count >= FbxDocument.MaxUserProperties || !key.StartsWith("User_", StringComparison.Ordinal)
                || p.Values.Length != 5 || p.Value<string>(1) != "KString" ||
                p.Value<string>(2) != "" || p.Value<string>(3) != "U")
                throw new NotSupportedException($"Unsupported FBX model property {key}.");
            string value = p.Value<string>(4);
            FbxDocument.CheckText(value, allowEmpty: true);
            user.Add(key, value);
        }
        double error = 0;
        var materials = ReadMaterials(objects, root.One("Connections"), model.Value<long>(), geometry.Value<long>(), ref error);
        var mesh = ReadMesh(name, geometry, materials, ref error);
        return new FbxDocument(mesh, version, user, bytes, error) { UvLayerName = ReadUvLayerName(geometry) };
    }

    private static string Name(FbxNode obj, string subtype)
    {
        string label = obj.Value<string>(1);
        string suffix = FbxDocument.ClassSeparator + obj.Name;
        if (obj.Values.Length != 3 || !label.EndsWith(suffix, StringComparison.Ordinal) || obj.Value<string>(2) != subtype)
            throw new NotSupportedException($"Unsupported FBX {obj.Name} class.");
        string name = label[..^suffix.Length];
        FbxDocument.CheckText(name);
        return name;
    }

    private static Dictionary<string, FbxNode> Properties(FbxNode owner)
    {
        var section = owner.One("Properties70");
        section.Only("P");
        Dictionary<string, FbxNode> result = new(StringComparer.Ordinal);
        foreach (var p in section.Children)
        {
            string key = p.Value<string>();
            FbxDocument.CheckText(key);
            if (!result.TryAdd(key, p) || p.Children.Length != 0)
                throw new InvalidDataException($"Duplicate or nested FBX property {key}.");
        }
        return result;
    }

    private static void ValidateAxes(FbxNode global)
    {
        global.Only("Version", "Properties70");
        var props = Properties(global);
        if (props.Count != 7) throw new NotSupportedException("Unsupported FBX global properties.");
        int Axis(string name) => props.TryGetValue(name, out var p) ? p.Value<int>(4)
            : throw new InvalidDataException($"Missing FBX axis {name}.");
        if (Axis("UpAxis") != 1 || Axis("UpAxisSign") != 1 || Axis("CoordAxis") != 0 ||
            Axis("CoordAxisSign") != 1 || Axis("FrontAxis") != 2 || Axis("FrontAxisSign") != -1 ||
            !props.TryGetValue("UnitScaleFactor", out var units) || units.Value<double>(4) != 1)
            throw new NotSupportedException("FBX must use right-handed Y-up centimetres.");
    }

    private static NeutralMeshMaterial[] ReadMaterials(FbxNode objects, FbxNode connections,
        long model, long geometry, ref double error)
    {
        // Material slots are assigned by connection order, independent of object declaration order.
        if (model == geometry || model == 0 || geometry == 0) throw new InvalidDataException("Invalid FBX IDs.");
        Dictionary<long, FbxNode> pending = [];
        foreach (var obj in objects.Children.Where(o => o.Name == "Material"))
        {
            long id = obj.Value<long>();
            if (id == 0 || id == model || id == geometry || !pending.TryAdd(id, obj))
                throw new InvalidDataException("Duplicate FBX ID.");
        }
        if (pending.Count is 0 or > FbxDocument.MaxMaterials) throw new InvalidDataException("Invalid FBX material count.");
        connections.Only("C");
        bool meshLinked = false, modelLinked = false;
        List<NeutralMeshMaterial> ordered = [];
        foreach (var link in connections.Children)
        {
            if (link.Values.Length != 3 || link.Value<string>() != "OO")
                throw new NotSupportedException("Unsupported FBX connection.");
            long from = link.Value<long>(1), to = link.Value<long>(2);
            if (from == geometry && to == model && !meshLinked) meshLinked = true;
            else if (from == model && to == 0 && !modelLinked) modelLinked = true;
            else if (to == model && pending.Remove(from, out var material))
                ordered.Add(ReadMaterial(material, ref error));
            else throw new InvalidDataException("Unexpected or duplicate FBX connection.");
        }
        if (!meshLinked || !modelLinked || pending.Count != 0)
            throw new InvalidDataException("Unconnected FBX object.");
        return ordered.ToArray();
    }

    private static NeutralMeshMaterial ReadMaterial(FbxNode node, ref double error)
    {
        node.Only("Version", "ShadingModel", "MultiLayer", "Properties70");
        var props = Properties(node);
        if (!node.One("ShadingModel").Value<string>().Equals("phong", StringComparison.OrdinalIgnoreCase)
            || (node.Children.Any(c => c.Name == "MultiLayer") && node.One("MultiLayer").Value<int>() != 0)
            || props.Count != 4 || !props.TryGetValue("Shininess", out var shine) || shine.Values.Length != 5)
            throw new NotSupportedException("Expected single-layer FBX Phong material.");
        float power = Number(shine.Value<double>(4), ref error);
        if (shine.Value<double>(4) < 0) throw new InvalidDataException("Invalid FBX shininess.");
        return new(Name(node, ""), new(Color("DiffuseColor", ref error), 1),
            Color("SpecularColor", ref error), power, Color("AmbientColor", ref error), EdgeEnabled: false);

        Vector3 Color(string key, ref double deviation)
        {
            if (!props.TryGetValue(key, out var p) || p.Values.Length != 7)
                throw new InvalidDataException($"Missing FBX color {key}.");
            return new(Number(p.Value<double>(4), ref deviation), Number(p.Value<double>(5), ref deviation),
                Number(p.Value<double>(6), ref deviation));
        }
    }

    private static float Number(double value, ref double error)
    {
        float result = (float)value;
        if (!float.IsFinite(result)) throw new InvalidDataException("Non-finite or oversized FBX number.");
        error = Math.Max(error, Math.Abs(value - result));
        return result;
    }

    private static string? ReadUvLayerName(FbxNode geometry)
    {
        var uv = geometry.One("LayerElementUV");
        if (!uv.Children.Any(child => child.Name == "Name")) return null;
        var name = uv.One("Name");
        if (name.Values is not [string text] || name.Children.Length != 0 || text.Contains('\0'))
            throw new InvalidDataException("Invalid FBX UV layer name.");
        return text;
    }

    private static T[] Layer<T>(FbxNode geometry, string type, string field)
    {
        var layer = geometry.One("LayerElement" + type);
        layer.Only("Version", "Name", "MappingInformationType", "ReferenceInformationType", field);
        if (layer.Value<int>() != 0 ||
            layer.One("MappingInformationType").Value<string>() != (type == "Material" ? "ByPolygon" : "ByVertice") ||
            layer.One("ReferenceInformationType").Value<string>() != (type == "Material" ? "IndexToDirect" : "Direct"))
            throw new NotSupportedException($"Unsupported FBX {type} mapping.");
        return layer.One(field).Value<T[]>();
    }

    private static NeutralMeshConversionInput ReadMesh(string name, FbxNode geometry,
        NeutralMeshMaterial[] materials, ref double error)
    {
        geometry.Only("GeometryVersion", "Vertices", "PolygonVertexIndex", "LayerElementNormal", "LayerElementUV",
            "LayerElementMaterial", "Layer");
        var layer = geometry.One("Layer");
        layer.Only("Version", "LayerElement");
        HashSet<string> required = ["LayerElementNormal", "LayerElementUV", "LayerElementMaterial"];
        foreach (var item in layer.Children.Where(n => n.Name == "LayerElement"))
            if (item.One("TypedIndex").Value<int>() != 0 || !required.Remove(item.One("Type").Value<string>()))
                throw new InvalidDataException("Invalid FBX layer reference.");
        if (layer.Value<int>() != 0 || required.Count != 0) throw new InvalidDataException("Incomplete FBX layer.");

        var xyz = geometry.One("Vertices").Value<double[]>();
        var normals = Layer<double>(geometry, "Normal", "Normals");
        var uv = Layer<double>(geometry, "UV", "UV");
        var slots = Layer<int>(geometry, "Material", "Materials");
        var indices = geometry.One("PolygonVertexIndex").Value<int[]>();
        if (xyz.Length is < 9 or > FbxDocument.MaxPoints * 3 || xyz.Length % 3 != 0 ||
            normals.Length != xyz.Length || uv.Length != xyz.Length / 3 * 2 ||
            slots.Length is 0 or > FbxDocument.MaxTriangles || indices.Length != slots.Length * 3)
            throw new InvalidDataException("Inconsistent FBX mesh dimensions.");

        var vertices = new NeutralMeshVertex[xyz.Length / 3];
        for (int i = 0; i < vertices.Length; i++)
            vertices[i] = new(Vector(xyz, i * 3, ref error), Vector(normals, i * 3, ref error),
                new(Number(uv[2 * i], ref error), Number(uv[2 * i + 1], ref error)));

        for (int i = 0; i < indices.Length; i++)
        {
            if ((indices[i] < 0) != (i % 3 == 2)) throw new InvalidDataException("Expected FBX triangles.");
            if (indices[i] < 0) indices[i] = ~indices[i];
            if (indices[i] >= vertices.Length) throw new InvalidDataException("Invalid FBX vertex index.");
        }
        List<SubmeshMaterialRange> ranges = [];
        for (int start = 0, stop; start < slots.Length; start = stop)
        {
            if ((uint)slots[start] >= materials.Length) throw new InvalidDataException("Invalid FBX material slot.");
            stop = start + 1;
            while (stop < slots.Length && slots[stop] == slots[start]) stop++;
            ranges.Add(new(slots[start], start * 3, (stop - start) * 3));
        }
        return new(name, vertices, indices, materials, [], ranges);

        static Vector3 Vector(double[] data, int offset, ref double error) =>
            new(Number(data[offset], ref error), Number(data[offset + 1], ref error), Number(data[offset + 2], ref error));
    }
}
