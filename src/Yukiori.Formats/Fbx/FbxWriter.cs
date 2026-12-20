// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats.Interchange;

namespace Yukiori.Formats.Fbx;

/// <summary>Writes the static FBX profile. No external resources are opened or resolved.</summary>
public static class FbxWriter
{
    private const long GeometryId = 1001;
    private const long ModelId = 1002;
    private const long FirstMaterialId = 1003;

    /// <summary>Validates and stages the whole payload before writing at the current position. Leaves output open.</summary>
    public static void Write(Stream output, FbxDocument document)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(document);
        if (!output.CanWrite) throw new ArgumentException("A writable stream is required.", nameof(output));
        FbxBinary.Wide(document.Version);
        var mesh = document.Mesh;
        FbxDocument.CheckText(mesh.Name);
        if (mesh.Vertices.Count is < 3 or > FbxDocument.MaxPoints ||
            mesh.Indices.Count is < 3 or > FbxDocument.MaxTriangles * 3 || mesh.Indices.Count % 3 != 0 ||
            mesh.Materials.Count is < 1 or > FbxDocument.MaxMaterials ||
            document.UserProperties.Count > FbxDocument.MaxUserProperties)
            throw new InvalidDataException("Invalid FBX mesh size, triangle count or property count.");
        if (mesh.Textures.Count != 0 || mesh.Bones is { Count: > 0 } || mesh.Morphs is { Count: > 0 } ||
            mesh.DisplayFrames is { Count: > 0 } || mesh.RigidBodies is { Count: > 0 } ||
            mesh.Joints is { Count: > 0 } || mesh.SoftBodies is { Count: > 0 } ||
            mesh.UnmappedFeatures is { Count: > 0 } || mesh.SourceMetadata != null ||
            !string.IsNullOrEmpty(mesh.EnglishName) || !string.IsNullOrEmpty(mesh.Comment) ||
            !string.IsNullOrEmpty(mesh.EnglishComment))
            throw new NotSupportedException("FBX static export cannot retain textures, rig, morphs, physics or extra metadata.");

        var materials = mesh.Materials.Select(Material).ToArray();
        List<FbxNode> links = [new("C", ["OO", ModelId, 0L]), new("C", ["OO", GeometryId, ModelId])];
        for (int i = 0; i < materials.Length; i++)
            links.Add(new("C", ["OO", FirstMaterialId + i, ModelId]));
        FbxNode model = new("Model", [ModelId, ObjectName(mesh.Name, "Model"), "Mesh"],
            new FbxNode("Version", [232]), new FbxNode("Properties70", [], UserProperties(document)),
            new FbxNode("Shading", [true]), new FbxNode("Culling", ["CullingOff"]));

        FbxBinary.Write(output, document.Version,
        [
            new("FBXHeaderExtension", [], new FbxNode("FBXHeaderVersion", [1003]),
                new FbxNode("FBXVersion", [document.Version]), new FbxNode("Creator", ["Yukiori"])),
            GlobalSettings(),
            new("Documents", [], new FbxNode("Count", [1]),
                new FbxNode("Document", [1L, "Scene", "Scene"], new FbxNode("RootNode", [0L]))),
            new("Definitions", [], new FbxNode("Version", [100]), new FbxNode("Count", [3 + materials.Length]),
                Definition("GlobalSettings", 1), Definition("Geometry", 1), Definition("Model", 1),
                Definition("Material", materials.Length)),
            new("Objects", [], [Geometry(mesh, document.UvLayerName ?? "UVMap"), model, ..materials]),
            new("Connections", [], links.ToArray())
        ]);
    }

    private static string ObjectName(string name, string type) => name + FbxDocument.ClassSeparator + type;
    private static FbxNode Definition(string type, int count) => new("ObjectType", [type], new FbxNode("Count", [count]));

    private static FbxNode GlobalSettings()
    {
        static FbxNode Axis(string name, int value) => new("P", [name, "int", "Integer", "", value]);
        return new("GlobalSettings", [], new FbxNode("Version", [1000]),
            new FbxNode("Properties70", [], Axis("UpAxis", 1), Axis("UpAxisSign", 1),
                Axis("FrontAxis", 2), Axis("FrontAxisSign", -1), Axis("CoordAxis", 0), Axis("CoordAxisSign", 1),
                new FbxNode("P", ["UnitScaleFactor", "double", "Number", "", 1d])));
    }

    private static FbxNode[] UserProperties(FbxDocument document)
    {
        List<FbxNode> values = [];
        foreach (var (key, value) in document.UserProperties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            FbxDocument.CheckText(key);
            FbxDocument.CheckText(value, allowEmpty: true);
            if (!key.StartsWith("User_", StringComparison.Ordinal))
                throw new NotSupportedException("Custom FBX property names must start with User_.");
            values.Add(new("P", [key, "KString", "", "U", value]));
        }
        return values.ToArray();
    }

    private static FbxNode Material(NeutralMeshMaterial m, int index)
    {
        ArgumentNullException.ThrowIfNull(m);
        FbxDocument.CheckText(m.Name);
        if (m.Diffuse.W != 1 || m != new NeutralMeshMaterial(m.Name, m.Diffuse, m.Specular, m.SpecularPower,
                m.Ambient, EdgeEnabled: false))
            throw new NotSupportedException("FBX requires opaque untextured Phong materials with EdgeEnabled=false.");
        if (!float.IsFinite(m.SpecularPower) || m.SpecularPower < 0)
            throw new InvalidDataException("Invalid FBX shininess.");
        static FbxNode Color(string key, Vector3 c)
        {
            RequireFinite(c);
            return new("P", [key, "Color", "", "A", (double)c.X, (double)c.Y, (double)c.Z]);
        }
        return new("Material", [FirstMaterialId + index, ObjectName(m.Name, "Material"), ""],
            new FbxNode("Version", [102]), new FbxNode("ShadingModel", ["phong"]),
            new FbxNode("MultiLayer", [0]), new FbxNode("Properties70", [],
                Color("DiffuseColor", new(m.Diffuse.X, m.Diffuse.Y, m.Diffuse.Z)),
                Color("SpecularColor", m.Specular), Color("AmbientColor", m.Ambient),
                new FbxNode("P", ["Shininess", "double", "Number", "A", (double)m.SpecularPower])));
    }

    private static void RequireFinite(Vector3 v)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
            throw new InvalidDataException("Non-finite FBX vector.");
    }

    private static FbxNode Geometry(NeutralMeshConversionInput mesh, string uvLayerName)
    {
        var slots = new int[mesh.Indices.Count / 3];
        if (mesh.Submeshes is { Count: > 0 } ranges)
        {
            if (ranges.Count > FbxDocument.MaxTriangles) throw new InvalidDataException("Too many FBX ranges.");
            foreach (var r in NeutralMeshConversionCore.ValidateAndOrderSubmeshes(ranges, mesh.Materials.Count, mesh.Indices.Count))
                Array.Fill(slots, r.MaterialIndex, r.IndexStart / 3, r.IndexCount / 3);
        }
        else if (mesh.Materials.Count != 1)
            throw new InvalidDataException("Multiple FBX materials require a complete triangle partition.");

        int count = mesh.Vertices.Count;
        var points = new double[count * 3];
        var normals = new double[count * 3];
        var uv = new double[count * 2];
        for (int i = 0; i < count; i++)
        {
            var v = mesh.Vertices[i];
            ArgumentNullException.ThrowIfNull(v);
            if (v.BoneIndices is { Count: > 0 } || v.BoneWeights is { Count: > 0 } || v.AdditionalUvs is { Count: > 0 }
                || v.WeightHint != NeutralVertexWeightHint.Auto || v.EdgeScale != 1 || v.SdefC != default ||
                v.SdefR0 != default || v.SdefR1 != default)
                throw new NotSupportedException($"FBX vertex {i} has skinning, extra UVs or edge attributes.");
            RequireFinite(v.Position);
            RequireFinite(v.Normal);
            if (!float.IsFinite(v.Uv.X) || !float.IsFinite(v.Uv.Y)) throw new InvalidDataException("Non-finite FBX UV.");
            (points[3 * i], points[3 * i + 1], points[3 * i + 2]) = (v.Position.X, v.Position.Y, v.Position.Z);
            (normals[3 * i], normals[3 * i + 1], normals[3 * i + 2]) = (v.Normal.X, v.Normal.Y, v.Normal.Z);
            (uv[2 * i], uv[2 * i + 1]) = (v.Uv.X, v.Uv.Y);
        }
        var indices = mesh.Indices.ToArray();
        for (int i = 0; i < indices.Length; i++)
        {
            if ((uint)indices[i] >= count) throw new InvalidDataException($"FBX index {i} outside control points.");
            if (i % 3 == 2) indices[i] = ~indices[i];
        }

        return new("Geometry", [GeometryId, ObjectName(mesh.Name, "Geometry"), "Mesh"],
            new FbxNode("GeometryVersion", [124]), new FbxNode("Vertices", [points]),
            new FbxNode("PolygonVertexIndex", [indices]),
            Layer("Normal", "Normals", normals), Layer("UV", "UV", uv, uvLayerName),
            Layer("Material", "Materials", slots),
            new FbxNode("Layer", [0], new FbxNode("Version", [100]), Reference("Normal"), Reference("UV"), Reference("Material")));
    }

    private static FbxNode Layer(string type, string field, Array data, string name = "") =>
        new("LayerElement" + type, [0], new FbxNode("Version", [type == "Normal" ? 101 : 100]),
            new FbxNode("Name", [name]),
            new FbxNode("MappingInformationType", [type == "Material" ? "ByPolygon" : "ByVertice"]),
            new FbxNode("ReferenceInformationType", [type == "Material" ? "IndexToDirect" : "Direct"]),
            new FbxNode(field, [data]));

    private static FbxNode Reference(string type) => new("LayerElement", [],
        new FbxNode("Type", ["LayerElement" + type]), new FbxNode("TypedIndex", [0]));
}
