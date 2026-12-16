// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Xunit;

namespace Yukiori.Formats.Tests;

public sealed class PmxModernV2AssetTests
{
    [Fact]
    public void OriginalStyleAdapterThreadsPmx21VertexColorUv2To4FullToonRampAndSmoothNormalsWithoutBreakingV1()
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rich-w1-uv4.pmx"));
        var model = PmxReader.Read(stream);

        var multiBandToon = new SceneTexture("toon/rich.bmp", 1, 3,
        [
            255, 250, 240, 255, // top (lit)
            180, 140, 120, 255, // mid
            80,  60,  90,  255, // bottom (shadow)
        ]);
        var baseTex = new SceneTexture("textures/rich/base.png", 1, 1, [200, 180, 160, 255]);

        SceneTexture? Load(string path) => path switch
        {
            "toon/rich.bmp" => multiBandToon,
            "textures/rich/base.png" => baseTex,
            _ => null,
        };

        // Modern default (retainToonTextures: false) must keep V1 ToonTexture == -1 while preserving full ToonRamp metadata.
        var adapted = PmxOriginalStyleAdapter.FromRestPose(model, Load);
        var snapshot = adapted.Scene.Snapshot;

        // PMX 2.1 VertexColor (material 2 has DrawMode.VertexColor = 0x20).
        Assert.False(snapshot.Materials[0].UseVertexColor);
        Assert.False(snapshot.Materials[1].UseVertexColor);
        Assert.True(snapshot.Materials[2].UseVertexColor);
        Assert.NotNull(snapshot.VertexColors);
        Assert.Equal(snapshot.VertexCount, snapshot.VertexColors!.Vertices.Length);
        for (int i = 0; i < snapshot.VertexCount; i++)
            Assert.Equal(model.Vertices[i].AdditionalUvs[0], snapshot.VertexColors.Vertices[i]);

        // Full UV1..UV4.
        Assert.NotNull(snapshot.AdditionalUvs);
        Assert.Equal(4, snapshot.AdditionalUvs!.ChannelCount);
        for (int ch = 1; ch <= 4; ch++)
        {
            Assert.True(snapshot.AdditionalUvs.HasChannel(ch));
            Assert.Equal(model.Vertices[0].AdditionalUvs[ch - 1], snapshot.AdditionalUvs.GetUv(0, ch));
        }

        // Full multi-band ToonRamp preserved while V1 ToonTexture stays -1.
        Assert.Equal(-1, snapshot.Materials[0].ToonTexture);
        var redRamp = snapshot.Materials[0].ToonRamp;
        Assert.NotNull(redRamp);
        Assert.Equal(SceneToonSourceKind.AuthoredSeparate, redRamp!.SourceKind);
        Assert.Same(multiBandToon, redRamp.Texture);
        var litSample = redRamp.SampleRamp(1f);
        var midSample = redRamp.SampleRamp(0.5f);
        var shadowSample = redRamp.SampleRamp(0f);
        Assert.True(litSample.X > midSample.X && midSample.X > shadowSample.X);

        // Common toon preset (material 1 uses common toon index 1) resolves cached procedural ramp.
        var blueRamp = snapshot.Materials[1].ToonRamp;
        Assert.NotNull(blueRamp);
        Assert.Equal(SceneToonSourceKind.CommonPreset, blueRamp!.SourceKind);
        Assert.Equal(1, blueRamp.CommonToonIndex);
        Assert.Null(blueRamp.Texture);
        var resolvedCommon = blueRamp.ResolveTexture();
        Assert.NotNull(resolvedCommon);
        Assert.Same(resolvedCommon, blueRamp.ResolveTexture());

        // Baked smooth normals present and finite.
        Assert.NotNull(snapshot.SmoothNormals);
        Assert.Equal(snapshot.VertexCount, snapshot.SmoothNormals!.Normals.Length);
        foreach (var n in snapshot.SmoothNormals.Normals)
        {
            Assert.True(float.IsFinite(n.X) && float.IsFinite(n.Y) && float.IsFinite(n.Z));
            Assert.True(n == Vector3.Zero || MathF.Abs(n.Length() - 1f) < 1e-4f);
        }
    }

    [Fact]
    public void SceneAdapterThreadsAdditionalUvsVertexColorsToonRampAndSmoothNormals()
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rich-w1-uv4.pmx"));
        var model = PmxReader.Read(stream);
        var toon = new SceneTexture("toon", 1, 2, [255, 255, 255, 255, 100, 90, 120, 255]);
        var adapted = PmxSceneAdapter.FromRestPose(model, path => path.Contains("toon") ? toon : new SceneTexture(path, 1, 1, [255, 255, 255, 255]));
        var snapshot = adapted.Snapshot;

        Assert.NotNull(snapshot.AdditionalUvs);
        Assert.Equal(4, snapshot.AdditionalUvs!.ChannelCount);
        Assert.NotNull(snapshot.VertexColors);
        Assert.True(snapshot.Materials[2].UseVertexColor);
        Assert.NotNull(snapshot.SmoothNormals);
        Assert.Equal(snapshot.VertexCount, snapshot.SmoothNormals!.Normals.Length);
        Assert.Same(toon, snapshot.Materials[0].ToonRamp?.Texture);
        Assert.Equal(SceneToonSourceKind.CommonPreset, snapshot.Materials[1].ToonRamp?.SourceKind);
    }

    [Fact]
    public void Pmx20WithoutAdditionalUvsOrVertexColorFallsBackGracefully()
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rich-w1-uv4.pmx"));
        var src = PmxReader.Read(stream);
        var header = new PmxHeader
        {
            Version = 2.0f,
            HeaderDataSize = src.Header.HeaderDataSize,
            TextEncoding = src.Header.TextEncoding,
            AdditionalUvCount = 0,
            VertexIndexSize = src.Header.VertexIndexSize,
            TextureIndexSize = src.Header.TextureIndexSize,
            MaterialIndexSize = src.Header.MaterialIndexSize,
            BoneIndexSize = src.Header.BoneIndexSize,
            MorphIndexSize = src.Header.MorphIndexSize,
            RigidBodyIndexSize = src.Header.RigidBodyIndexSize,
        };
        var vertices = src.Vertices.Select(v => new PmxVertex
        {
            Position = v.Position,
            Normal = v.Normal,
            Uv = v.Uv,
            AdditionalUvs = [],
            WeightType = v.WeightType,
            BoneIndices = v.BoneIndices,
            BoneWeights = v.BoneWeights,
            SdefC = v.SdefC,
            SdefR0 = v.SdefR0,
            SdefR1 = v.SdefR1,
            EdgeScale = v.EdgeScale,
        }).ToArray();
        var materials = src.Materials.Select(m => new PmxMaterial
        {
            Name = m.Name,
            EnglishName = m.EnglishName,
            Diffuse = m.Diffuse,
            Specular = m.Specular,
            SpecularPower = m.SpecularPower,
            Ambient = m.Ambient,
            DrawMode = m.DrawMode & ~PmxDrawModeFlags.VertexColor,
            EdgeColor = m.EdgeColor,
            EdgeSize = m.EdgeSize,
            TextureIndex = -1,
            SphereTextureIndex = -1,
            SphereMode = PmxSphereMode.None,
            ToonMode = PmxToonMode.Separate,
            ToonTextureIndex = -1,
            Memo = m.Memo,
            FaceVertexCount = m.FaceVertexCount,
        }).ToArray();
        var pmx20 = new PmxModel
        {
            Header = header,
            Name = src.Name,
            EnglishName = src.EnglishName,
            Comment = src.Comment,
            EnglishComment = src.EnglishComment,
            Vertices = vertices,
            Faces = src.Faces,
            Materials = materials,
            Textures = [],
            Bones = src.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = [],
        };

        var result = PmxOriginalStyleAdapter.FromRestPose(pmx20);
        var snapshot = result.Scene.Snapshot;
        Assert.Null(snapshot.AdditionalUvs);
        Assert.Null(snapshot.VertexColors);
        Assert.NotNull(snapshot.SmoothNormals);
        Assert.All(snapshot.Materials, m =>
        {
            Assert.False(m.UseVertexColor);
            Assert.Equal(SceneToonSourceKind.None, m.ToonRamp!.SourceKind);
            Assert.Equal(Vector3.One, m.ToonRamp.SampleRamp(0.25f));
        });
    }
}
