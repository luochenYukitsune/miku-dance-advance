// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12FaceGeometricShadeTests
{
    private const int Width = 129, Height = 97;
    private static readonly string[] Families =
        [T8cTestHelpers.EndfieldStyleId, T8cTestHelpers.EndfieldStyleId, T8cTestHelpers.MmdStyleId];

    [Fact]
    public void OnlyExplicitFaceConsumesGeometricStrengthAndEqualityUsesConsumedValues()
    {
        var body = T8cTestHelpers.CreateDirectMap(Families);
        var faceOne = Map(1);
        var face = Map(.35f);
        Assert.True(D3D12SurfaceStyleMap.Equivalent(body, faceOne));
        Assert.False(D3D12SurfaceStyleMap.Equivalent(body, face));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(face, Map(.35f, .1f)));
        Assert.False(D3D12SurfaceStyleMap.Equivalent(face, Map(.36f)));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(Map(0), Map(-0f)));
        Assert.Equal(.35f, face.EffectiveGeometricShadowStrength(0));
        Assert.Equal(1, face.EffectiveGeometricShadowStrength(1));
        Assert.Equal(1, face.EffectiveGeometricShadowStrength(2));
        Assert.Throws<ArgumentOutOfRangeException>(() => face.EffectiveGeometricShadowStrength(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => face.EffectiveGeometricShadowStrength(face.Count));
        var mmd = T8cTestHelpers.CreateDirectMap([T8cTestHelpers.MmdStyleId],
            [new(D3D12CharacterMaterialRole.Face, FaceGeometricShadowStrength: 0)]);
        Assert.True(D3D12SurfaceStyleMap.Equivalent(mmd, null));
        Assert.Equal(1, new D3D12CharacterMaterialStyle(D3D12CharacterMaterialRole.Face).FaceGeometricShadowStrength);
    }

    [Theory]
    [InlineData(-.01f)]
    [InlineData(1.01f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void GeometricStrengthRejectsNonfiniteAndOutOfRangeEvenOnUnusedBody(float strength)
    {
        var value = new D3D12CharacterMaterialStyle(FaceGeometricShadowStrength: strength);
        Assert.Throws<ArgumentOutOfRangeException>(value.Validate);
        Assert.Throws<ArgumentOutOfRangeException>(() => Map(1, strength).Validate(Fixture()));
    }

    [Fact, Trait("Category", "Gpu")]
    public void ActualCastShadowIsLightenedOnlyOnFaceAndDefaultRestoresWithNoNewPipelinesOrOrdinaryReadbacks()
    {
        using var session = new D3D12FrameSession();
        var frame = Fixture();
        var plainMap = T8cTestHelpers.CreateDirectMap(Families);
        var original = session.Capture(frame, Width, Height, surfaceStyles: plainMap);
        var selected = session.Capture(frame, Width, Height, surfaceStyles: Map(.35f));
        var face = Project(frame, new(-.9f, 0, 0));
        var body = Project(frame, new(.9f, 0, 0));
        var expectedBody = LinearToSrgb(new Vector3(float.Lerp(SrgbToLinear(.2f) * .92f, 1.05f, .22f)));
        var expectedFace = LinearToSrgb(new Vector3(float.Lerp(SrgbToLinear(.2f) * .92f, 1.05f, .26f)));
        D3D12OriginalFrameTests.AssertPixel(original, face.X, face.Y, new(expectedBody, 1));
        D3D12OriginalFrameTests.AssertPixel(selected, face.X, face.Y, new(expectedFace, 1));
        Assert.Equal(Pixel(original, body), Pixel(selected, body));
        for (int offset = 3; offset < original.Rgba.Length; offset += 4)
            Assert.Equal(original.Rgba[offset], selected.Rgba[offset]);
        Assert.Equal(selected.Rgba, session.Capture(frame, Width, Height, surfaceStyles: Map(1)).Rgba);
        Assert.Equal(original.Rgba, session.Capture(frame, Width, Height, surfaceStyles: plainMap).Rgba);
        var warm = session.Statistics!;
        long readbacks = session.Runtime.Readbacks;
        foreach (float strength in new[] { 0f, .35f, 1f, .6f, .35f })
        {
            using var output = session.Render(frame, Width, Height, surfaceStyles: Map(strength));
            Assert.Equal(0, output.Statistics.ReadbackCount);
            Assert.Equal(warm.PipelineCreations, output.Statistics.PipelineCreations);
            Assert.Equal(warm.ShaderCompilations, output.Statistics.ShaderCompilations);
        }
        Assert.Equal(readbacks, session.Runtime.Readbacks);
        long submissions = session.Runtime.Submissions;
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Render(frame, Width, Height, surfaceStyles: Map(float.NaN)));
        Assert.Equal(submissions, session.Runtime.Submissions);
        Assert.False(session.Runtime.IsRecording);
    }

    [Theory, InlineData(false), InlineData(true)]
    [Trait("Category", "Gpu")]
    public void PartialGeometricVisibilityIsRemappedAfterTheNormalBandWithoutChangingRawAlphaOrAuthoredSpecular(bool subTexture)
    {
        using var session = new D3D12FrameSession();
        var frame = Fixture(partial: true, subTexture: subTexture);
        var authoredSpecular = new Vector3(.6f, .4f, .2f);
        var specular = Fixture(partial: true, subTexture: subTexture, specular: authoredSpecular);
        var bodyMap = T8cTestHelpers.CreateDirectMap(Families);
        var faceMap = FaceMap(.35f, .35f);
        var before = session.Capture(frame, Width, Height, surfaceStyles: bodyMap);
        var after = session.Capture(frame, Width, Height, surfaceStyles: faceMap);
        var beforeSpec = session.Capture(specular, Width, Height, surfaceStyles: bodyMap);
        var afterSpec = session.Capture(specular, Width, Height, surfaceStyles: faceMap);
        var p = Project(frame, new(-.9f, 0, 0));
        var body = Project(frame, new(.9f, 0, 0));
        var a = Pixel(before, p); var b = Pixel(after, p);
        var c = Pixel(beforeSpec, p); var d = Pixel(afterSpec, p);
        Assert.True(b[0] > a[0], "V2 Face stage CSM shadow lift (0.26 vs Body 0.22) must brighten.");
        float rawAlpha = subTexture ? .75f * (128 / 255f) * (128 / 255f) * (.26f + .8f * .74f) : 1f;
        var diffLin = SrgbToLinear(new Vector3(.9f, .8f, .7f)) * (subTexture ? SrgbToLinear(128 / 255f) : 1f);
        float endfieldFaceCel = float.Lerp(SrgbToLinear(.2f) * .92f, 1.05f, .26f);
        var expectedFace = LinearToSrgb(diffLin * endfieldFaceCel * rawAlpha);
        for (int ch = 0; ch < 3; ch++)
            Assert.InRange(Math.Abs(b[ch] - expectedFace[ch] * 255), 0, 1.5f);
        var bodyA = Pixel(before, body); var bodyC = Pixel(beforeSpec, body);
        var bodyB = Pixel(after, body); var bodyD = Pixel(afterSpec, body);
        Assert.True(bodyC[0] > bodyA[0] + 2, "Authored nonzero specular must remain observable on Body.");
        Assert.Equal(bodyA, bodyB);
        Assert.Equal(bodyC, bodyD);
        // V2 keeps Face free of plastic Blinn highlights while Body preserves Blinn.
        Assert.Equal(b, d);
        Assert.Equal(a[3], b[3]); Assert.Equal(c[3], d[3]);
        Assert.InRange(Math.Abs(a[3] - rawAlpha * 255), 0, 1.5f);
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            var oldPixel = Pixel(before, (x, y)); var newPixel = Pixel(after, (x, y));
            Assert.Equal(oldPixel[3], newPixel[3]);
            if (body.X < Width / 2 ? x < Width / 2 : x > Width / 2)
                Assert.Equal(oldPixel, newPixel);
        }
    }

    private static D3D12SurfaceStyleMap Map(float geometry, float unusedBody = 1)
        => T8cTestHelpers.CreateDirectMap(Families, [new(D3D12CharacterMaterialRole.Face, 1, geometry),
            new(FaceGeometricShadowStrength: unusedBody), new(D3D12CharacterMaterialRole.Face, 0, 0)]);

    private static D3D12SurfaceStyleMap FaceMap(float normal, float geometry)
        => T8cTestHelpers.CreateDirectMap(Families, [new(D3D12CharacterMaterialRole.Face, normal, geometry), new(), new()]);

    private static OriginalFrameScene Fixture(bool partial = false, bool subTexture = false, Vector3? specular = null)
    {
        var normal = -Vector3.UnitZ;
        SceneVertex[] Quad(float left, float right, float z) =>
            [new(new(left, -.8f, z), normal, Vector2.Zero), new(new(right, -.8f, z), normal, Vector2.Zero),
                new(new(right, .8f, z), normal, Vector2.Zero), new(new(left, .8f, z), normal, Vector2.Zero)];
        float occRight = partial ? -.1f : 1.8f;
        var vertices = Quad(-1.8f, -.2f, 0).Concat(Quad(.2f, 1.8f, 0)).Concat(Quad(-1.8f, occRight, -4)).ToArray();
        Vector4 color = partial ? new(.9f, .8f, .7f, subTexture ? .75f : 1) : Vector4.One;
        var materials = Enumerable.Range(0, 3).Select(i => new SceneMaterial(i == 2 ? "stage occluder" : "explicit " + i, i * 6, 6,
            color, specular ?? Vector3.Zero, Vector3.Zero, 1, subTexture ? 0 : -1)).ToArray();
        var binding = new OriginalStyleMaterialBinding(new(.2f), subTexture ? 1 : -1,
            subTexture ? OriginalSphereMode.SubTexture : OriginalSphereMode.None, true);
        if (subTexture) binding = binding with { TextureFactors = OriginalMaterialTextureFactors.Identity with
            { Toon = new(new(1, 1, 1, .8f), Vector4.Zero) } };
        var additional = subTexture ? new SceneAdditionalUvs(1,
            Enumerable.Repeat(new SceneAdditionalUvVertex(new(.25f, .25f, 0, 0), default, default, default), 12).ToArray()) : null;
        var mesh = new SceneSnapshot(vertices, [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6, 8, 10, 9, 8, 11, 10], materials,
            subTexture ? [new("diffuse alpha", 1, 1, [255, 255, 255, 128]), new("subtexture alpha", 1, 1, [128, 128, 128, 128])] : null,
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3.6f, .1f, 20),
            lightDirection: -Vector3.UnitZ, additionalUvs: additional);
        var projection = Matrix4x4.CreateLookAt(new(0, 0, -5), Vector3.Zero, Vector3.UnitY) * Matrix4x4.CreateOrthographic(4, 4, .1f, 20);
        return new(new(mesh, [binding, binding, binding], new(new(.602f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                SelfShadow: new(projection, 64, 64, true, false, OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual),
                BackgroundColor: Vector4.Zero) with { ModernV2 = NeutralModernV2(enableSceneCsm: true) },
            materials: [new(false, true, false), new(false, true, false), new(true, false, false, SurfaceEnabled: false, ShadowDoubleSided: true)]);
    }

    private static ModernV2Options NeutralModernV2(bool enableSceneCsm = false) => new(ToneMapping: ModernV2ToneMappingMode.None,
        LightingFeedback: ModernV2TestOptions.NeutralFeedback,
        Shadow: new(EnablePerCharacterShadow: false, EnableSceneCsm: enableSceneCsm, EnableContactShadow: false));
    private static float SrgbToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    private static Vector3 SrgbToLinear(Vector3 v) => new(SrgbToLinear(v.X), SrgbToLinear(v.Y), SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
    private static Vector3 LinearToSrgb(Vector3 v) => new(LinearToSrgb(v.X), LinearToSrgb(v.Y), LinearToSrgb(v.Z));

    private static (int X, int Y) Project(OriginalFrameScene frame, Vector3 point)
    {
        var p = Vector4.Transform(new Vector4(point, 1), frame.Surface.Snapshot.Camera.ViewProjection(Width, Height));
        return ((int)((p.X / p.W * .5f + .5f) * Width), (int)((.5f - p.Y / p.W * .5f) * Height));
    }

    private static byte[] Pixel(RenderedFrame frame, (int X, int Y) p)
        => frame.Rgba.AsSpan((p.Y * Width + p.X) * 4, 4).ToArray();
}
