// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text;
using Xunit;
using Yukiori.Formats.Interchange;

namespace Yukiori.Formats.Tests;

public sealed class InterchangeOutputTests
{
    private static NeutralMeshConversionInput Mesh() => new(
        "Strip",
        [new(Vector3.Zero, Vector3.UnitZ, default, [0], [1]),
         new(Vector3.UnitX, Vector3.UnitZ, default, [0], [1]),
         new(Vector3.UnitY, Vector3.UnitZ, default, [0], [1]),
         new(Vector3.One, Vector3.UnitZ, default, [0], [1])],
        [0, 1, 2, 2, 1, 3, 0, 2, 3],
        [new("Red", new(1, 0, 0, 1), default, 7, default),
         new("Blue", new(0, 0, 1, 0.5f), default, -4, default, EdgeSize: float.NaN)],
        [], [new(1, 0, 3), new(0, 3, 3), new(1, 6, 3)],
        Bones: [new("Root", -1, Vector3.Zero)]);

    [Fact]
    public void MaterialFallbacksAreVisibleBeforeWriting()
    {
        var input = Mesh();
        var inspection = NeutralMeshConversionCore.InspectForPmx(input);
        var result = NeutralMeshConversionCore.ConvertToPmx(input);
        Assert.Equal(inspection.Entries, result.Diagnostics.Entries);
        Assert.True(inspection.RequiresPreWriteNotice);
        var changes = inspection.GetByCategory(ConversionDiagnosticCategory.TextureAndMaterial);
        Assert.Equal(["Materials[1].SpecularPower", "Materials[1].EdgeSize"], changes.Select(e => e.Target));
        Assert.All(changes, e => Assert.Equal(ConversionFidelity.Approximated, e.Fidelity));
        Assert.Equal(-4f, input.Materials[1].SpecularPower);
        Assert.True(float.IsNaN(input.Materials[1].EdgeSize));
    }

    [Fact]
    public void UnrelatedExtensionDoesNotBackARecoveryClaim()
    {
        var input = Mesh() with
        {
            SourceMetadata = new("vrm", "avatar.vrm", proprietaryExtensions:
                [ProprietaryExtensionPayload.FromUtf8Json("vendor.color", "{}")]),
            UnmappedFeatures = [new(ConversionDiagnosticCategory.Physics, "VRMC_springBone",
                "Spring constraints omitted.", RetainedInExtensions: true)]
        };
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.InspectForPmx(input));
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(input));
    }

    [Fact]
    public void IndependentPmxLayoutPreservesMaterialFacesAndWinding()
    {
        var result = NeutralMeshConversionCore.ConvertToPmx(Mesh());
        using var reader = new BinaryReader(new MemoryStream(PmxWriter.ToBytes(result.Package.Model)));
        Assert.Equal("PMX "u8.ToArray(), reader.ReadBytes(4));
        Assert.Equal(2f, reader.ReadSingle());
        // Eight globals, UTF-8, no extra UVs and one-byte indices in this fixture.
        Assert.Equal(new byte[] { 8, 1, 0, 1, 1, 1, 1, 1, 1 }, reader.ReadBytes(9));
        string Text() => Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32()));
        for (int i = 0; i < 4; i++) Text();
        Assert.Equal(4, reader.ReadInt32());
        for (int i = 0; i < 4; i++)
        {
            reader.ReadBytes(32); // position, normal, UV
            Assert.Equal(0, reader.ReadByte()); // BDEF1
            Assert.Equal(0, reader.ReadByte());
            Assert.Equal(1f, reader.ReadSingle());
        }
        Assert.Equal(9, reader.ReadInt32());
        Assert.Equal(new byte[] { 2, 1, 3, 0, 1, 2, 0, 2, 3 }, reader.ReadBytes(9));
        Assert.Equal(0, reader.ReadInt32()); // textures
        Assert.Equal(2, reader.ReadInt32());
        CheckMaterial("Red", new(1, 0, 0, 1), 7, 3);
        CheckMaterial("Blue", new(0, 0, 1, 0.5f), 0, 6);
        Assert.Equal(1, reader.ReadInt32()); // bones

        void CheckMaterial(string name, Vector4 color, float power, int indexCount)
        {
            Assert.Equal(name, Text());
            Text();
            Assert.Equal(color, new Vector4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
            reader.ReadBytes(12); // specular
            Assert.Equal(power, reader.ReadSingle());
            reader.ReadBytes(12 + 1 + 16); // ambient, flags, edge color
            Assert.Equal(1f, reader.ReadSingle());
            Assert.Equal(new byte[] { 255, 255, 0, 0, 255 }, reader.ReadBytes(5));
            Text();
            Assert.Equal(indexCount, reader.ReadInt32());
        }
    }
}
