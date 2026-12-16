// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;

namespace Mda.Integration.Tests;

internal static class D3D12MeshTests
{
    public static SceneSnapshot Quad(bool flipUv = false, bool darkToon = false, bool largeIndices = false, bool withOccludedTriangle = false)
    {
        int offset = largeIndices ? 65536 : 0;
        var vertices = new SceneVertex[offset + (withOccludedTriangle ? 7 : 4)];
        Array.Fill(vertices, new SceneVertex(Vector3.Zero, -Vector3.UnitZ, Vector2.Zero));
        Vector3[] p = [new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0), new(-1, 1, 0)];
        Vector2[] uv = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
        for (int i = 0; i < 4; i++) vertices[offset + i] = new(p[i], -Vector3.UnitZ, flipUv ? new(1 - uv[i].X, uv[i].Y) : uv[i]);
        uint o = (uint)offset;
        uint[] indices = [o, o + 1, o + 2, o, o + 2, o + 3];
        SceneMaterial[] materials = [new("checker", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1, 0, 1)];
        if (withOccludedTriangle)
        {
            vertices[4] = new(new(-1, -1, 1), -Vector3.UnitZ, Vector2.Zero);
            vertices[5] = new(new(1, -1, 1), -Vector3.UnitZ, Vector2.Zero);
            vertices[6] = new(new(0, 1, 1), -Vector3.UnitZ, Vector2.Zero);
            indices = [0, 1, 2, 0, 2, 3, 4, 5, 6];
            materials = [materials[0], new("behind", 6, 3, new(0, 0, 1, 1), Vector3.Zero, Vector3.Zero, 1, -1, 1)];
        }
        byte value = darkToon ? (byte)64 : (byte)255;
        SceneTexture[] textures = [new("checker", 2, 2, [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 0, 255]), new("toon", 1, 1, [value, value, value, 255])];
        return new(vertices, indices, materials, textures, camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4, .1f, 20));
    }
}

internal static class D3D12OriginalOutlineTests
{
    public static OriginalFrameScene Box()
    {
        Vector3[] p = [new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0), new(-1, 1, 0), new(-1, -1, .12f), new(1, -1, .12f), new(1, 1, .12f), new(-1, 1, .12f)];
        var vertices = p.Select((v, i) => new SceneVertex(v, new(v.X, v.Y, i < 4 ? -.2f : .2f), Vector2.Zero)).ToArray();
        uint[] indices = [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 1, 2, 6, 1, 6, 5, 2, 3, 7, 2, 7, 6, 3, 0, 4, 3, 4, 7];
        var mesh = new SceneSnapshot(vertices, indices, [new("box", 0, 36, Vector4.One, Vector3.Zero, Vector3.Zero, 1)], camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 4, .1f, 20));
        var surface = new OriginalStyleScene(mesh, [new(Vector3.One)], new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));
        var outline = new OriginalOutlineData(vertices.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1, 0)), [new(1, new(0, 0, 0, 1))]);
        return new(surface, outline, OriginalOutlineTests.Options(20));
    }
}
