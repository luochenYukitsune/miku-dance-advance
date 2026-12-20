// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Numerics;
using Yukiori.Formats.Fbx;
using Yukiori.Formats.Interchange;
using Xunit;

namespace Yukiori.Formats.Tests;

public sealed class FbxRoundtripTests
{
    private static NeutralMeshVertex Vertex(float x, float y, float z = 0) =>
        new(new Vector3(x, y, z), Vector3.UnitZ, new Vector2(x / 2, y / 3));

    private static NeutralMeshMaterial Material(string name, Vector4 color) =>
        new(name, color, new(.25f), 16, new(.125f), EdgeEnabled: false);

    private static NeutralMeshConversionInput Sample() => new("折面",
        [Vertex(0, 0), Vertex(2, 0), Vertex(2, 3), Vertex(0, 3, -1)],
        [0, 1, 2, 0, 2, 3], [Material("赤", new(1, 0, 0, 1)), Material("Blue", new(0, 0, 1, 1))], [],
        [new(0, 3, 3), new(1, 0, 3)]);

    [Theory]
    [InlineData(7400)]
    [InlineData(7500)]
    public void StaticMeshKeepsOrderAndUserProperties(int version)
    {
        using var file = new MemoryStream();
        var sample = Sample();
        FbxWriter.Write(file, new FbxDocument(sample, version, new Dictionary<string, string> { ["User_Tag"] = "自制" }));
        file.Position = 0;
        var document = FbxReader.Read(file);
        Assert.Equal(version, document.Version);
        Assert.Equal("自制", document.UserProperties["User_Tag"]);
        Assert.Equal(sample.Name, document.Mesh.Name);
        Assert.Equal(sample.Vertices, document.Mesh.Vertices);
        Assert.Equal(sample.Indices, document.Mesh.Indices);
        Assert.Equal(sample.Materials, document.Mesh.Materials);
        Assert.Equal([new SubmeshMaterialRange(1, 0, 3), new(0, 3, 3)], document.Mesh.Submeshes);
        using var saved = new MemoryStream();
        FbxWriter.Write(saved, document);
        Assert.Equal(file.ToArray(), saved.ToArray());
    }

    private static byte[] Encode(int version = 7400)
    {
        using var output = new MemoryStream();
        FbxWriter.Write(output, new(Sample(), version));
        return output.ToArray();
    }

    // Locate the property by its literal on-wire name, independently of the production node reader.
    private static int After(byte[] bytes, ReadOnlySpan<byte> key)
    {
        int start = bytes.AsSpan().IndexOf(key);
        Assert.True(start >= 0);
        return start + key.Length;
    }

    [Theory]
    [InlineData(7400)]
    [InlineData(7500)]
    public void PreservesExplicitUvLayerName(int version)
    {
        byte[] input = Encode(version);
        // Replace the default UV layer name at equal UTF-8 width, keeping all FBX offsets intact.
        int start = After(input, "UVMap"u8) - "UVMap"u8.Length;
        "UV雪"u8.CopyTo(input.AsSpan(start));

        var document = FbxReader.Read(new MemoryStream(input));
        Assert.Equal(input, document.GetOriginalBytes());
        Assert.False(document.ImportDiagnostics!.RequiresPreWriteNotice);
        using var output = new MemoryStream();
        FbxWriter.Write(output, document);
        Assert.Equal(input, output.ToArray());
    }

    [Theory]
    [InlineData(7400, 13)]
    [InlineData(7500, 25)]
    public void BinaryFieldsMatchIndependentLittleEndianValues(int version, int header)
    {
        byte[] bytes = Encode(version);
        Assert.True(bytes.AsSpan().StartsWith("Kaydara FBX Binary  \0\u001a\0"u8));
        Assert.Equal(version, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(23)));
        Assert.Equal("FBXHeaderExtension"u8.ToArray(), bytes.AsSpan(27 + header, 18).ToArray());
        int end = checked((int)(header == 13 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(27))
            : BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(27))));
        Assert.True(bytes.AsSpan(end + header).StartsWith("GlobalSettings"u8));
        int index = After(bytes, "PolygonVertexIndexi"u8);
        Assert.Equal(new int[] { 6, 0, 24, 0, 1, -3, 0, 2, -4 },
            Enumerable.Range(0, 9).Select(i => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(index + 4 * i))));
        int slots = After(bytes, "Materialsi"u8);
        Assert.Equal(new int[] { 2, 0, 8, 1, 0 },
            Enumerable.Range(0, 5).Select(i => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(slots + 4 * i))));
        int vertices = After(bytes, "Verticesd"u8);
        Assert.Equal(-1, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(vertices + 12 + 8 * 11)));
    }

    [Theory]
    [InlineData("skin")]
    [InlineData("ambiguous")]
    [InlineData("overlap")]
    [InlineData("index")]
    [InlineData("number")]
    [InlineData("texture")]
    [InlineData("version")]
    [InlineData("property")]
    public void RejectedWritesPreserveDestinationAndPosition(string fault)
    {
        var m = Sample();
        var v = m.Vertices.ToArray();
        if (fault == "skin") v[0] = v[0] with { BoneIndices = [0], BoneWeights = [1] };
        if (fault == "number") v[2] = v[2] with { Uv = new(float.NaN, 0) };
        m = fault switch
        {
            "ambiguous" => m with { Submeshes = null },
            "overlap" => m with { Submeshes = [new(0, 0, 6), new(1, 3, 3)] },
            "index" => m with { Indices = [0, 1, 2, 0, 2, 4] },
            "texture" => m with { Textures = [new("test", 1, 1, NeutralPixelFormat.Rgba8Unorm, new byte[4])] },
            _ => m with { Vertices = v }
        };
        var doc = new FbxDocument(m, fault == "version" ? 7300 : 7400,
            fault == "property" ? new Dictionary<string, string> { ["Lcl Translation"] = "unexpected" } : null);
        using var destination = new MemoryStream();
        destination.Write("keep"u8);
        destination.Position = 2;
        void Export() => FbxWriter.Write(destination, doc);
        if (fault == "overlap") Assert.Throws<ArgumentException>(Export);
        else if (fault is "ambiguous" or "index" or "number") Assert.Throws<InvalidDataException>(Export);
        else Assert.Throws<NotSupportedException>(Export);
        Assert.Equal(2, destination.Position);
        Assert.Equal("keep"u8.ToArray(), destination.ToArray());
    }

    [Theory]
    [InlineData("offset")]
    [InlineData("length")]
    [InlineData("version")]
    [InlineData("index")]
    [InlineData("triangle")]
    [InlineData("slot")]
    [InlineData("link")]
    [InlineData("footer")]
    [InlineData("nonfinite")]
    [InlineData("uvName")]
    public void RejectsDamagedRecords(string fault)
    {
        byte[] data = Encode(7500);
        void Put(int start, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(start), value);
        switch (fault)
        {
            case "offset": data[34] = 128; break;
            case "length": Put(After(data, "Verticesd"u8), int.MaxValue); break;
            case "version": Put(After(data, "FBXVersionI"u8), 7400); break;
            case "index": Put(After(data, "PolygonVertexIndexi"u8) + 12, 4); break;
            case "triangle": Put(After(data, "PolygonVertexIndexi"u8) + 20, 2); break;
            case "slot": Put(After(data, "Materialsi"u8) + 12, 2); break;
            case "link": Put(After(data, "OOL"u8), 12); break;
            case "footer": data[^1] ^= 1; break;
            case "uvName": data[After(data, "UVMap"u8) - 1] = 0; break;
            case "nonfinite": BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(After(data, "Verticesd"u8) + 12), double.NaN); break;
        }
        Assert.Throws<InvalidDataException>(() => FbxReader.Read(new MemoryStream(data)));
    }

    [Fact]
    public void BudgetCurrentPositionOriginalAndRoundingAreIndependent()
    {
        byte[] data = Encode();
        int at = After(data, "Verticesd"u8) + 12;
        BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(at), 0.1);
        using var source = new MemoryStream();
        source.WriteByte(42);
        source.Write(data);
        source.Position = 1;
        var doc = FbxReader.Read(source, data.Length);
        Assert.Equal(0.1f, doc.Mesh.Vertices[0].Position.X);
        Assert.True(doc.ImportDiagnostics!.HasApproximation);
        Assert.Equal(Math.Abs(.1 - .1f), doc.ImportDiagnostics.Entries.Single(e => e.MaxDeviation.HasValue).MaxDeviation);
        byte[] copy = doc.GetOriginalBytes()!;
        copy[at] ^= 1;
        Assert.Equal(data, doc.GetOriginalBytes());
        source.Position = 1;
        Assert.Throws<InvalidDataException>(() => FbxReader.Read(source, data.Length - 1));
        Assert.True(source.CanRead);
    }

    [Theory]
    [InlineData("mapping")]
    [InlineData("compression")]
    [InlineData("version")]
    [InlineData("transform")]
    [InlineData("unsupportedDefinition")]
    [InlineData("unshaded")]
    public void UnsupportedFeaturesDoNotDisappearOnImport(string feature)
    {
        using var stream = new MemoryStream();
        FbxWriter.Write(stream, new(Sample(), 7400, new Dictionary<string, string> { ["User_Offset"] = "value" }));
        byte[] bytes = stream.ToArray();
        switch (feature)
        {
            case "mapping":
                "ByPolygon"u8.CopyTo(bytes.AsSpan(After(bytes, "ByVertice"u8) - 9));
                break;
            case "compression":
                bytes[After(bytes, "Verticesd"u8) + 4] = 1;
                break;
            case "version":
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(23), 7600);
                break;
            case "unsupportedDefinition":
                int count = After(bytes, "ObjectTypeS"u8);
                int value = After(bytes.AsSpan(count).ToArray(), "CountI"u8);
                "Other"u8.CopyTo(bytes.AsSpan(count + value - 6));
                break;
            case "unshaded":
                bytes[After(bytes, "ShadingC"u8)] = 0;
                break;
            case "transform":
                "Lcl "u8.CopyTo(bytes.AsSpan(After(bytes, "User_"u8) - 5));
                break;
        }
        Assert.Throws<NotSupportedException>(() => FbxReader.Read(new MemoryStream(bytes)));
    }

    [Fact]
    public void SingleMaterialWithoutRangesCoversEveryTriangle()
    {
        var sample = Sample();
        using var output = new MemoryStream();
        output.WriteByte(17);
        FbxWriter.Write(output, new(sample with { Submeshes = null, Materials = [sample.Materials[1]] }));
        Assert.Equal(17, output.GetBuffer()[0]);
        output.Position = 1;
        var result = FbxReader.Read(output);
        Assert.Equal(new SubmeshMaterialRange(0, 0, 6), Assert.Single(result.Mesh.Submeshes!));
        Assert.False(result.ImportDiagnostics!.HasApproximation);
    }
}
