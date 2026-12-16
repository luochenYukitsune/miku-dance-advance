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
public sealed class D3D12FaceMaterialTests
{
    private const int Width = 129, Height = 97;
    private static readonly string[] Families =
        [T8cTestHelpers.WutheringStyleId, T8cTestHelpers.WutheringStyleId, T8cTestHelpers.MmdStyleId];

    [Fact]
    public void ExplicitMaterialRolesAreDetachedAndOnlyConsumedByTheSelectedFamily()
    {
        var settings = new[] { new D3D12CharacterMaterialStyle(D3D12CharacterMaterialRole.Face),
            new D3D12CharacterMaterialStyle(FaceNormalShadeStrength: 0),
            new D3D12CharacterMaterialStyle(D3D12CharacterMaterialRole.Face, 0) };
        var map = T8cTestHelpers.CreateDirectMap(Families, settings);
        settings[0] = new(D3D12CharacterMaterialRole.Face, 0);
        map.Validate(Rows());
        Assert.Equal(.35f, map.EffectiveNormalShadeStrength(0));
        Assert.Equal(1, map.EffectiveNormalShadeStrength(1));
        Assert.Equal(1, map.EffectiveNormalShadeStrength(2));
        var mutable = Assert.IsAssignableFrom<IList<D3D12CharacterMaterialStyle>>(map.CharacterMaterials);
        Assert.Throws<NotSupportedException>(() => mutable[0] = new());
        var defaults = T8cTestHelpers.CreateDirectMap(Families);
        Assert.All(defaults.CharacterMaterials, item => Assert.Equal(D3D12CharacterMaterialRole.Body, item.Role));
        Assert.All(Enumerable.Range(0, defaults.Count), i => Assert.Equal(1, defaults.EffectiveNormalShadeStrength(i)));
        Assert.Throws<ArgumentOutOfRangeException>(() => map.EffectiveNormalShadeStrength(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => map.EffectiveNormalShadeStrength(map.Count));
    }

    [Fact]
    public void EffectiveEqualityIgnoresUnusedRolesAndStrengthsButDetectsRealFaceChanges()
    {
        var body = T8cTestHelpers.CreateDirectMap(Families);
        var faceOne = Map(1, .8f);
        var face = Map(.35f, .8f);
        Assert.True(D3D12SurfaceStyleMap.Equivalent(body, faceOne));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(face, Map(.35f, .1f)));
        Assert.False(D3D12SurfaceStyleMap.Equivalent(face, Map(.36f)));
        Assert.False(D3D12SurfaceStyleMap.Equivalent(body, face));
        Assert.True(D3D12SurfaceStyleMap.Equivalent(Map(0), Map(-0f)));
        var mmd = T8cTestHelpers.CreateDirectMap([T8cTestHelpers.MmdStyleId], [new(D3D12CharacterMaterialRole.Face, 0)]);
        Assert.True(mmd.IsDefault);
        Assert.True(D3D12SurfaceStyleMap.Equivalent(null, mmd));
    }

    [Theory]
    [InlineData(-.01f)]
    [InlineData(1.01f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void NonfiniteAndOutOfRangeValuesAreRejectedEvenOnAnUnusedBody(float strength)
    {
        var setting = new D3D12CharacterMaterialStyle(FaceNormalShadeStrength: strength);
        Assert.Throws<ArgumentOutOfRangeException>(setting.Validate);
        Assert.Throws<ArgumentOutOfRangeException>(() => T8cTestHelpers.CreateDirectMap(Families,
            [setting, new(), new()]).Validate(Rows()));
    }

    [Fact]
    public void InvalidRolesMissingExtraAndNullMaterialSettingsAreRejected()
    {
        var frame = Rows();
        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12CharacterMaterialStyle((D3D12CharacterMaterialRole)42).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => T8cTestHelpers.CreateDirectMap(Families,
            [new((D3D12CharacterMaterialRole)42), new(), new()]).Validate(frame));
        Assert.Throws<ArgumentException>(() => T8cTestHelpers.CreateDirectMap(Families, []).Validate(frame));
        Assert.Throws<ArgumentException>(() => T8cTestHelpers.CreateDirectMap(Families,
            [new(), new(), new(), new()]).Validate(frame));
        Assert.Throws<ArgumentException>(() => T8cTestHelpers.CreateDirectMap(Families,
            [null!, new(), new()]).Validate(frame));
    }

    [Theory, InlineData(false), InlineData(true)]
    [Trait("Category", "Gpu")]
    public void FaceBrightensOnlyTheExplicitMaterialAndKeepsRawMorphSubTextureAlphaExact(bool subTexture)
    {
        using var session = new D3D12FrameSession();
        var frame = Rows(subTexture: subTexture);
        var bodyMap = T8cTestHelpers.CreateDirectMap(Families);
        var body = session.Capture(frame, Width, Height, surfaceStyles: bodyMap);
        var face = session.Capture(frame, Width, Height, surfaceStyles: Map(.35f));
        var sample = Project(frame, new(0, .9f, 0));
        Assert.True(Pixel(face, sample.X, sample.Y)[0] > Pixel(body, sample.X, sample.Y)[0]);
        int changed = 0, unaffected = 0;
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            var before = Pixel(body, x, y); var after = Pixel(face, x, y);
            Assert.Equal(before[3], after[3]);
            // Every other row is a different material: Body and MMD are untouched.
            if (y >= Height * .4f)
            {
                Assert.Equal(before, after);
                if (before[3] != 0) unaffected++;
            }
            else if (!before.SequenceEqual(after)) changed++;
        }
        Assert.True(changed > 100); Assert.True(unaffected > 200);
        Assert.Equal(face.Rgba, session.Capture(frame, Width, Height, surfaceStyles: Map(.35f)).Rgba);
        Assert.Equal(body.Rgba, session.Capture(frame, Width, Height, surfaceStyles: bodyMap).Rgba);

        var warm = session.Statistics!; long readbacks = session.Runtime.Readbacks;
        foreach (float strength in new[] { 0f, .25f, .35f, .6f, 1f, 0f })
        {
            using var rendered = session.Render(frame, Width, Height, surfaceStyles: Map(strength));
            Assert.Equal(0, rendered.Statistics.ReadbackCount);
            Assert.Equal(warm.ShaderCompilations, rendered.Statistics.ShaderCompilations);
            Assert.Equal(warm.PipelineCreations, rendered.Statistics.PipelineCreations);
            Assert.InRange(rendered.Statistics.CachedResources, 0, warm.CachedResources + 2);
        }
        Assert.Equal(readbacks, session.Runtime.Readbacks);
    }

    [Fact, Trait("Category", "Gpu")]
    public void AuthoredBlinnIncrementIsNotBrightenedWithTheFaceDiffuseBand()
    {
        using var session = new D3D12FrameSession();
        var plain = Rows(nDotL: .025f); var specular = Rows(nDotL: .025f, specular: new(.5f, .3f, .25f));
        var map = T8cTestHelpers.CreateDirectMap(Families);
        var bodyBase = session.Capture(plain, Width, Height, surfaceStyles: map);
        var bodySpec = session.Capture(specular, Width, Height, surfaceStyles: map);
        var faceBase = session.Capture(plain, Width, Height, surfaceStyles: Map(.35f));
        var faceSpec = session.Capture(specular, Width, Height, surfaceStyles: Map(.35f));
        var sample = Project(plain, new(0, .9f, 0));
        var a = Pixel(bodyBase, sample.X, sample.Y); var b = Pixel(bodySpec, sample.X, sample.Y);
        var c = Pixel(faceBase, sample.X, sample.Y); var d = Pixel(faceSpec, sample.X, sample.Y);
        var mesh = specular.Surface.Snapshot;
        var camera = mesh.Camera;
        var viewProjection = camera.ViewProjection(Width, Height);
        Matrix4x4.Invert(viewProjection, out var inverseViewProjection);
        var selectedClip = Vector4.Transform(new Vector4(0, .9f, 0, 1), viewProjection);
        var pixelClip = new Vector4((sample.X + .5f) / Width * 2 - 1,
            1 - (sample.Y + .5f) / Height * 2, selectedClip.Z / selectedClip.W, 1);
        var world = Vector4.Transform(pixelClip, inverseViewProjection);
        var position = new Vector3(world.X, world.Y, world.Z) / world.W;
        var normal = mesh.Vertices[0].Normal;
        var light = Vector3.Normalize(mesh.LightDirection);
        var halfVector = Vector3.Normalize(light + Vector3.Normalize(camera.Eye - position));
        var host = OriginalStyleMath.ResolveHostColors(mesh.Materials[0], specular.Surface.Profile);
        float lobe = MathF.Pow(MathF.Max(0, Vector3.Dot(normal, halfVector)), host.SpecularPower.W);
        float rawNdotL = Vector3.Dot(normal, light);
        float wutheringT = Math.Clamp((rawNdotL + .15f) / .30f, 0, 1);
        float band = wutheringT * wutheringT * (3f - 2f * wutheringT);
        var diffLin = SrgbToLinear(new Vector3(.6f, .4f, .2f));
        var directLin = diffLin * float.Lerp(SrgbToLinear(.2f) * .92f, 1.05f, band);
        float directPeak = MathF.Max(directLin.X, MathF.Max(directLin.Y, directLin.Z));
        float headroom = float.Lerp(.28f, 1f, Math.Clamp(1.14f - directPeak, 0f, 1f));
        float specGate = Smoothstep(.12f, .48f, lobe) * .24f + Smoothstep(.36f, .74f, lobe) * .62f;
        var specLin = SrgbToLinear(new Vector3(host.SpecularPower.X, host.SpecularPower.Y, host.SpecularPower.Z)) * (specGate * band * headroom);
        var expectedBodySpec = LinearToSrgb(directLin + specLin);
        for (int channel = 0; channel < 3; channel++)
        {
            Assert.True(b[channel] > a[channel] + 2, "A nonzero authored highlight must actually be observable on Body.");
            Assert.InRange(Math.Abs(b[channel] - expectedBodySpec[channel] * 255), 0, 1.2f);
        }
        // V2 keeps Face free of plastic Blinn highlights while Body preserves Blinn.
        Assert.Equal(c, d);
        Assert.True(c[0] > a[0]);
        Assert.Equal(a[3], c[3]); Assert.Equal(b[3], d[3]);
    }

    [Fact, Trait("Category", "Gpu")]
    public void ZeroFaceNormalShadeStillReceivesTheActualGeneratedGeometricShadow()
    {
        using var session = new D3D12FrameSession();
        SceneVertex[] Quad(float left, float right, float z) =>
            [new(new(left, -.8f, z), -Vector3.UnitZ, Vector2.Zero), new(new(right, -.8f, z), -Vector3.UnitZ, Vector2.Zero),
                new(new(right, .8f, z), -Vector3.UnitZ, Vector2.Zero), new(new(left, .8f, z), -Vector3.UnitZ, Vector2.Zero)];
        var vertices = Quad(-1.8f, -.2f, 0).Concat(Quad(.2f, 1.8f, 0)).Concat(Quad(-1.8f, 1.8f, -4)).ToArray();
        var mesh = new SceneSnapshot(vertices, [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6, 8, 10, 9, 8, 11, 10],
            Enumerable.Range(0, 3).Select(i => new SceneMaterial(i == 2 ? "stage occluder" : "explicit " + i,
                i * 6, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1)).ToArray(),
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3.6f, .1f, 20), lightDirection: -Vector3.UnitZ);
        var projection = Matrix4x4.CreateLookAt(new(0, 0, -5), Vector3.Zero, Vector3.UnitY) * Matrix4x4.CreateOrthographic(4, 4, .1f, 20);
        var surface = new OriginalStyleScene(mesh, [new(new(.2f)), new(new(.2f)), new(new(.2f))],
            new(new(.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));
        var options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            SelfShadow: new(projection, 64, 64, true, false, OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual),
            BackgroundColor: Vector4.Zero) with { ModernV2 = NeutralModernV2(enableSceneCsm: true) };
        var shadowed = new OriginalFrameScene(surface, options: options,
            materials: [new(false, true, false), new(false, true, false), new(true, false, false, SurfaceEnabled: false, ShadowDoubleSided: true)]);
        var unshadowed = new OriginalFrameScene(surface, options: options,
            materials: [new(false, false, false), new(false, false, false), new(true, false, false, SurfaceEnabled: false, ShadowDoubleSided: true)]);
        var map = T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId, T8cTestHelpers.MmdStyleId, T8cTestHelpers.MmdStyleId],
            [new(D3D12CharacterMaterialRole.Face, 0), new(), new()]);
        var on = session.Capture(shadowed, Width, Height, surfaceStyles: map);
        var off = session.Capture(unshadowed, Width, Height, surfaceStyles: map);
        var sample = Project(shadowed, new(-.9f, 0, 0));
        var expectedFaceShadow = LinearToSrgb(new Vector3(float.Lerp(SrgbToLinear(.2f) * .92f, 1.05f, .26f)));
        var expectedBodyShadow = LinearToSrgb(new Vector3(float.Lerp(SrgbToLinear(.2f) * .92f, 1.05f, .22f)));
        D3D12OriginalFrameTests.AssertPixel(on, sample.X, sample.Y, new(expectedFaceShadow, 1));
        D3D12OriginalFrameTests.AssertPixel(off, sample.X, sample.Y, Vector4.One);
        var body = session.Capture(shadowed, Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId, T8cTestHelpers.MmdStyleId, T8cTestHelpers.MmdStyleId]));
        D3D12OriginalFrameTests.AssertPixel(body, sample.X, sample.Y, new(expectedBodyShadow, 1));
    }

    [Fact, Trait("Category", "Gpu")]
    public void EffectiveFaceChangesResetActualAaAndGiOnceAndUnusedChangesKeepHistory()
    {
        using var session = new D3D12FrameSession();
        var source = Rows();
        var frame = new OriginalFrameScene(source.Surface, options: source.Options! with
        {
            CameraOverride = source.Surface.Snapshot.Camera with { VerticalFovDegrees = 45 },
            BackgroundColor = new(0, 0, 0, 1)
        }, materials: source.Materials);
        var temporal = new D3D12TemporalUpscalingOptions
        {
            Mode = D3D12TemporalUpscalingMode.Fsr,
            LoaderPath = Environment.GetEnvironmentVariable("MMD_FSR_LOADER_PATH")
                ?? throw new InvalidOperationException("Set MMD_FSR_LOADER_PATH for this explicit actual-SDK GPU test.")
        };
        var gi = new RayGiOptions(LightingMode.SoftwareRayTracing, SamplesPerPixel: 4,
            Composition: RayGiComposition.ToonPalette, Denoiser: RayGiDenoiser.TemporalSpatial);
        Render(T8cTestHelpers.CreateDirectMap(Families), 1, "FirstFrame", "FirstFrame");
        Render(Map(1, .1f), 2, "None", "None");
        Render(Map(.35f), 1, "ExplicitReset", "ExplicitRequest");
        Render(Map(.35f, .8f), 2, "None", "None");
        long submissions = session.Runtime.Submissions, reads = session.Runtime.Readbacks;
        var bad = Map(float.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Render(frame, Width, Height, gi,
            temporalUpscaling: temporal, surfaceStyles: bad));
        Assert.Equal(submissions, session.Runtime.Submissions);
        Assert.Equal(reads, session.Runtime.Readbacks);
        Assert.False(session.Runtime.IsRecording);
        Render(Map(.35f, .2f), 3, "None", "None");
        Assert.Throws<OperationCanceledException>(() => session.RenderForPresent(frame, Width, Height, gi,
            (_, _) => throw new OperationCanceledException("Abort the changed face before Submit."),
            temporalUpscaling: temporal, surfaceStyles: Map(0)));
        Render(Map(.35f), 4, "None", "AbortedFrame");
        Render(Map(1), 1, "ExplicitReset", "ExplicitRequest");
        Render(T8cTestHelpers.CreateDirectMap(Families), 2, "None", "None");

        void Render(D3D12SurfaceStyleMap map, ulong frames, string giReason, string aaReason)
        {
            using var output = session.Render(frame, Width, Height, gi, temporalUpscaling: temporal, surfaceStyles: map);
            Assert.Equal(0, output.Statistics.ReadbackCount);
            Assert.Equal(1, output.Statistics.SubmissionCount);
            var lighting = Assert.IsType<D3D12RayGiStatistics>(session.RayGiStatistics);
            Assert.Equal(frames, lighting.TemporalHistoryFrames);
            Assert.Equal(giReason, lighting.TemporalResetReason);
            var aa = Assert.IsType<D3D12TemporalUpscalingStatistics>(output.Statistics.TemporalUpscaling);
            Assert.Equal(aaReason, aa.ResetReason);
        }
    }

    private static D3D12SurfaceStyleMap Map(float strength, float unusedBodyStrength = .35f)
        => T8cTestHelpers.CreateDirectMap(Families, [new(D3D12CharacterMaterialRole.Face, strength),
            new(FaceNormalShadeStrength: unusedBodyStrength), new(D3D12CharacterMaterialRole.Face, 0)]);

    private static OriginalFrameScene Rows(bool subTexture = false, float nDotL = -.175f, Vector3? specular = null)
    {
        var normal = new Vector3(nDotL, 0, -MathF.Sqrt(1 - nDotL * nDotL));
        var vertices = new List<SceneVertex>();
        foreach (float y in new[] { .9f, 0f, -.9f })
            vertices.AddRange([new(new(-.8f, y - .3f, 0), normal, Vector2.Zero),
                new(new(.8f, y - .3f, 0), normal, Vector2.Zero),
                new(new(.8f, y + .3f, 0), normal, Vector2.Zero),
                new(new(-.8f, y + .3f, 0), normal, Vector2.Zero)]);
        var materials = Enumerable.Range(0, 3).Select(i => new SceneMaterial($"explicit {i}", i * 6, 6,
            new(.6f, .4f, .2f, subTexture ? .75f : 1), specular ?? Vector3.Zero, Vector3.Zero, 1, subTexture ? 0 : -1)).ToArray();
        var binding = new OriginalStyleMaterialBinding(new(.2f), subTexture ? 1 : -1,
            subTexture ? OriginalSphereMode.SubTexture : OriginalSphereMode.None, true);
        if (subTexture) binding = binding with { TextureFactors = OriginalMaterialTextureFactors.Identity with
        {
            Diffuse = new(new(.8f, .7f, .6f, 1), Vector4.Zero),
            Toon = new(new(1, 1, 1, .2f), Vector4.Zero)
        } };
        var additional = subTexture ? new SceneAdditionalUvs(1,
            Enumerable.Repeat(new SceneAdditionalUvVertex(new(.25f, .25f, 0, 0), default, default, default), 12).ToArray()) : null;
        var scene = new SceneSnapshot(vertices.ToArray(), [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6, 8, 10, 9, 8, 11, 10], materials,
            subTexture ? [new("diffuse alpha", 1, 1, [255, 255, 255, 128]), new("sphere alpha", 1, 1, [128, 128, 128, 128])] : null,
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3.6f, .1f, 20), lightDirection: Vector3.UnitX, additionalUvs: additional);
        return new(new(scene, [binding, binding, binding],
            new(new(.602f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero) with { ModernV2 = NeutralModernV2() });
    }

    private static ModernV2Options NeutralModernV2(bool enableSceneCsm = false) => new(ToneMapping: ModernV2ToneMappingMode.None,
        LightingFeedback: ModernV2TestOptions.NeutralFeedback,
        Shadow: new(EnablePerCharacterShadow: false, EnableSceneCsm: enableSceneCsm, EnableContactShadow: false));
    private static float SrgbToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    private static Vector3 SrgbToLinear(Vector3 v) => new(SrgbToLinear(v.X), SrgbToLinear(v.Y), SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
    private static Vector3 LinearToSrgb(Vector3 v) => new(LinearToSrgb(v.X), LinearToSrgb(v.Y), LinearToSrgb(v.Z));
    private static float Smoothstep(float e0, float e1, float x) { float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f); return t * t * (3f - 2f * t); }

    private static (int X, int Y) Project(OriginalFrameScene frame, Vector3 point)
    {
        var clip = Vector4.Transform(new Vector4(point, 1), frame.Surface.Snapshot.Camera.ViewProjection(Width, Height));
        return ((int)((clip.X / clip.W * .5f + .5f) * Width), (int)((.5f - clip.Y / clip.W * .5f) * Height));
    }
    private static byte[] Pixel(RenderedFrame frame, int x, int y) => frame.Rgba.AsSpan((y * Width + x) * 4, 4).ToArray();
}
