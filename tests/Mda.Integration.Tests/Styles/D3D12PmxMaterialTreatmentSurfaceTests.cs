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

/// <summary>Independent RGB/HSV witnesses for the opt-in ordinary PMX adapter.
/// No source graph, palette asset or game-specific mask is used by these fixtures.</summary>
[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12PmxMaterialTreatmentSurfaceTests
{
    private const int Width = 129, Height = 97;
    private static readonly Vector3 Color = new(.7f, .3f, .1f);
    private static readonly Vector3 Toon = new(.2f, .3f, .4f);
    private static readonly Vector3 DarkNormal = new(-.6f, 0, -.8f);

    public static IEnumerable<object[]> Families()
    {
        foreach (var family in T8cTestHelpers.ModernStyleIds) yield return [family];
    }

    public static IEnumerable<object[]> Variants()
    {
        foreach (var family in Families())
        foreach (var variant in T8cTestHelpers.SurfaceVariants())
            yield return [family[0], .. variant];
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "SlowShaderCompile")]
    public void EveryActualFamilyVariantCompilesInModernV2(string family)
    {
        var shader = T8cTestHelpers.CompilePluginV2Surface(family, "default");
        Assert.Equal(new byte[] { 68, 88, 66, 67 }, shader[..4]);
        string source = T8cTestHelpers.GetPluginV2SurfaceSource(family, "default");
        Assert.Contains("MdaV2EvaluateSurface", source, StringComparison.Ordinal);
    }

    [Theory, MemberData(nameof(Families))]
    [Trait("Category", "Gpu")]
    public void SectorBasedHsvOracleKeepsHueValueGraysAndCapsOnlySaturation(string family)
    {
        using var session = new D3D12FrameSession();
        foreach (var rgb in new[] { Color, new Vector3(.1f, .6f, .3f), new Vector3(.2f, .1f, .65f), new Vector3(.37f), Vector3.Zero })
        foreach (float saturation in new[] { .5f, 1f, 2f })
        {
            var frame = Surface(rgb);
            var actual = session.Capture(frame, Width, Height, surfaceStyles: Map(family, saturation));
            float effSat = family == T8cTestHelpers.StarRailStyleId ? MathF.Min(saturation, 1.18f) : saturation;
            AssertPixel(actual, LinearToSrgb(GradeSaturation(SrgbToLinear(rgb) * 1.05f, effSat)));
            if (saturation == 1 || rgb.X == rgb.Y && rgb.Y == rgb.Z)
                Assert.Equal(session.Capture(frame, Width, Height, surfaceStyles: Map(family)).Rgba, actual.Rgba);
        }
    }

    [Theory, MemberData(nameof(Families))]
    [Trait("Category", "Gpu")]
    public void ExplicitWidthIsMultipliedAfterDefaultResolutionAndOutsideProjectionUsesTheSamePalette(string family)
    {
        using var session = new D3D12FrameSession();
        float dot = family == T8cTestHelpers.EndfieldStyleId ? -.18f : -.05f;
        var normal = new Vector3(dot, 0, -MathF.Sqrt(1 - dot * dot));
        foreach (bool custom in new[] { false, true })
        foreach (bool outside in new[] { false, true })
        {
            var frame = Surface(Color, normal: normal, outside: outside, response: custom ? new(.5f, .08f) : null);
            float width = (custom ? .08f : .1f) * 1.4f * (family == T8cTestHelpers.WutheringStyleId ? 2f : 1f);
            float blend = Band(family, dot, .5f, width);
            var direct = SrgbToLinear(Color) * Vector3.Lerp(SrgbToLinear(Toon) * .92f, new Vector3(1.05f), blend);
            var expected = LinearToSrgb(GradeSaturation(direct, .75f));
            AssertPixel(session.Capture(frame, Width, Height, surfaceStyles: Map(family, .75f, 1.4f)), expected);
        }
    }

    [Theory, MemberData(nameof(Families))]
    [Trait("Category", "Gpu")]
    public void OrdinaryIdentityAndDormantMmdRetainExactRgbaWhileProtectedRolesAndDedicatedPayloadsIgnoreOrRejectTreatments(string family)
    {
        using var session = new D3D12FrameSession();
        var frame = Surface(Color, normal: DarkNormal, textured: true);
        foreach (var role in new[] { D3D12CharacterMaterialRole.Body, D3D12CharacterMaterialRole.Hair,
            D3D12CharacterMaterialRole.Face, D3D12CharacterMaterialRole.Eye })
        {
            var settings = new D3D12CharacterMaterialStyle(role);
            var baseline = session.Capture(frame, Width, Height, surfaceStyles: T8cTestHelpers.CreateDirectMap([family], [settings]));
            if (role is D3D12CharacterMaterialRole.Face or D3D12CharacterMaterialRole.Eye)
            {
                foreach (var payload in new[] { new D3D12PmxMaterialTreatment(), new(.5f, 1.4f) })
                    Assert.Throws<ArgumentException>(() => T8cTestHelpers.CreateDirectMap([family],
                        [settings with { PmxMaterialTreatment = payload }]).Validate(frame));
                continue;
            }
            Assert.Equal(baseline.Rgba, session.Capture(frame, Width, Height,
                surfaceStyles: T8cTestHelpers.CreateDirectMap([family], [settings with { PmxMaterialTreatment = new() }])).Rgba);
            var mmd = session.Capture(frame, Width, Height, surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.MmdStyleId], [settings]));
            Assert.Equal(mmd.Rgba, session.Capture(frame, Width, Height, surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.MmdStyleId],
                [settings with { PmxMaterialTreatment = new(.5f, 1.4f) }])).Rgba);
        }
        D3D12CharacterMaterialStyle? dedicated = family switch
        {
            T8cTestHelpers.StarRailStyleId or T8cTestHelpers.WutheringStyleId => T8cTestHelpers.MaterialWithBinding(family,
                T8cTestHelpers.StarMcHairBinding(family, 0, 0, highlightCoefficient: 0, intensity: 0), D3D12CharacterMaterialRole.Hair, frame: frame),
            _ => null,
        };
        if (dedicated is not null)
        {
            var dedicatedBase = session.Capture(frame, Width, Height, surfaceStyles: T8cTestHelpers.CreateDirectMap([family], [dedicated]));
            foreach (var payload in new[] { new D3D12PmxMaterialTreatment(), new(.5f, 1.4f) })
            {
                var withTreatment = T8cTestHelpers.CreateDirectMap([family], [dedicated with { PmxMaterialTreatment = payload }]);
                Assert.Null(withTreatment.EffectivePmxMaterialTreatment(0));
                Assert.Equal(dedicatedBase.Rgba, session.Capture(frame, Width, Height, surfaceStyles: withTreatment).Rgba);
            }
        }
    }

    [Theory, MemberData(nameof(Families))]
    [Trait("Category", "Gpu")]
    public void MixedOrdinaryFaceEyeDedicatedAndMmdDrawsKeepEveryUnselectedPixelExact(string family)
    {
        using var session = new D3D12FrameSession();
        var source = Surface(Color, normal: DarkNormal, textured: true); var mesh = source.Surface.Snapshot;
        float[] rows = [1.1f, .55f, 0, -.55f, -1.1f];
        var vertices = rows.SelectMany(y => mesh.Vertices.ToArray().Select(v => v with
            { Position = new(v.Position.X, v.Position.Y * .25f + y, 0) })).ToArray();
        var indices = Enumerable.Range(0, rows.Length).SelectMany(i => new uint[]
            { (uint)(i * 4), (uint)(i * 4 + 2), (uint)(i * 4 + 1), (uint)(i * 4), (uint)(i * 4 + 3), (uint)(i * 4 + 2) }).ToArray();
        var materials = Enumerable.Range(0, rows.Length).Select(i => mesh.Materials[0] with { StartIndex = i * 6 }).ToArray();
        var scene = new SceneSnapshot(vertices, indices, materials, mesh.Textures, mesh.World, mesh.Camera, mesh.LightDirection);
        var frame = new OriginalFrameScene(new(scene, Enumerable.Repeat(source.Surface.Materials[0], rows.Length), source.Surface.Profile), options: source.Options);
        var dedicated = family switch
        {
            T8cTestHelpers.StarRailStyleId or T8cTestHelpers.WutheringStyleId => T8cTestHelpers.MaterialWithBinding(family,
                T8cTestHelpers.StarMcHairBinding(family, 0, 0, highlightCoefficient: 0, intensity: 0), D3D12CharacterMaterialRole.Hair, frame: frame),
            _ => new(D3D12CharacterMaterialRole.Hair),
        };
        D3D12CharacterMaterialStyle[] settings = [new(), new(D3D12CharacterMaterialRole.Face), new(D3D12CharacterMaterialRole.Eye), dedicated, new()];
        string[] families = [family, family, family, family, T8cTestHelpers.MmdStyleId];
        var baseline = session.Capture(frame, Width, Height, surfaceStyles: T8cTestHelpers.CreateDirectMap(families, settings));
        var selected = settings.ToArray(); selected[0] = selected[0] with { PmxMaterialTreatment = new(.5f, 1.4f) };
        var actual = session.Capture(frame, Width, Height, surfaceStyles: T8cTestHelpers.CreateDirectMap(families, selected));
        int Y(float worldY) => (int)((.5f - worldY / mesh.Camera.OrthographicHeight) * Height);
        Assert.NotEqual(PixelAt(baseline, Width / 2, Y(rows[0])), PixelAt(actual, Width / 2, Y(rows[0])));
        for (int y = Y(.8f); y < Height; y++)
            Assert.Equal(baseline.Rgba.AsSpan(y * Width * 4, Width * 4).ToArray(), actual.Rgba.AsSpan(y * Width * 4, Width * 4).ToArray());
        for (int i = 1; i < rows.Length; i++) Assert.True(PixelAt(actual, Width / 2, Y(rows[i]))[3] > 0);
        AssertCoverage(baseline, actual);
    }

    [Theory, MemberData(nameof(Families))]
    [Trait("Category", "Gpu")]
    public void AuthoredHighlightIncrementRemainsIndependentOfTheTreatedDiffuse(string family)
    {
        using var session = new D3D12FrameSession();
        var plain = Surface(Color); var mesh = plain.Surface.Snapshot;
        var specular = new Vector3(.25f, .15f, .08f);
        var scene = new SceneSnapshot(mesh.Vertices.ToArray(), mesh.Indices, [mesh.Materials[0] with { Specular = specular }],
            mesh.Textures, mesh.World, mesh.Camera, mesh.LightDirection);
        var highlighted = new OriginalFrameScene(new(scene, plain.Surface.Materials, plain.Surface.Profile), options: plain.Options);
        var direct = SrgbToLinear(Color) * 1.05f;
        float directPeak = MathF.Max(direct.X, MathF.Max(direct.Y, direct.Z));
        float headroom = float.Lerp(.28f, 1f, Math.Clamp(1.14f - directPeak, 0f, 1f));
        float specScale = family switch
        {
            T8cTestHelpers.StarRailStyleId => (.22f + .68f) * headroom,
            T8cTestHelpers.WutheringStyleId => (.24f + .62f) * headroom,
            _ => (.16f + .36f) * headroom,
        };
        var specLin = SrgbToLinear(specular) * specScale;
        foreach (float saturation in new[] { .5f, 1f })
        {
            var baseline = session.Capture(plain, Width, Height, surfaceStyles: Map(family, saturation));
            var actual = session.Capture(highlighted, Width, Height, surfaceStyles: Map(family, saturation));
            AssertPixel(baseline, LinearToSrgb(GradeSaturation(direct, saturation)));
            AssertPixel(actual, LinearToSrgb(GradeSaturation(direct + specLin, saturation)));
            var a = Pixel(baseline); var b = Pixel(actual);
            for (int channel = 0; channel < 3; channel++) Assert.True(b[channel] > a[channel] + 2);
            AssertCoverage(baseline, actual);
        }
    }

    [Theory]
    [InlineData(OriginalSphereMode.Multiply, false), InlineData(OriginalSphereMode.Multiply, true)]
    [InlineData(OriginalSphereMode.Add, false), InlineData(OriginalSphereMode.Add, true)]
    [InlineData(OriginalSphereMode.SubTexture, false), InlineData(OriginalSphereMode.SubTexture, true)]
    [Trait("Category", "Gpu")]
    public void PostMorphEndpointPrecedesSphereAndSubTextureWhileCoverageAndStraightAlphaStayRaw(OriginalSphereMode sphere, bool straight)
    {
        using var session = new D3D12FrameSession();
        var frame = Surface(Color, normal: DarkNormal, textured: true, sphere: sphere, straight: straight, transparent: true, morph: true);
        var ordinary = session.Capture(frame, Width, Height, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId));
        var actual = session.Capture(frame, Width, Height, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, .5f));
        var texel = SrgbToLinear(new Vector3(220 / 255f, 240 / 255f, 128 / 255f));
        var postMorph = Vector3.Max(texel * new Vector3(.8f, .7f, .6f) + new Vector3(.1f, .05f, .02f), Vector3.Zero);
        var sphereColor = SrgbToLinear(new Vector3(210 / 255f, 230 / 255f, 250 / 255f));
        var albedo = SrgbToLinear(Color) * postMorph;
        if (sphere != OriginalSphereMode.Add) albedo *= sphereColor;
        float alpha = .6f * (200 / 255f);
        if (sphere == OriginalSphereMode.SubTexture) alpha *= (220 / 255f) * .4f;
        var direct = albedo * (SrgbToLinear(Toon) * .92f);
        var endpoint = LinearToSrgb(GradeSaturation(direct, .5f) * (straight ? 1f : alpha));
        AssertPixel(actual, endpoint, alpha);
        AssertCoverage(ordinary, actual);
        Assert.NotEqual(Pixel(ordinary), Pixel(actual));
    }

    [Fact, Trait("Category", "Gpu")]
    public void HdrAfterTextureMorphIsPreservedBeforeSphereAndSignedColorsPassThroughExactly()
    {
        using var session = new D3D12FrameSession();
        var hdr = Surface(Color, textured: true, sphere: OriginalSphereMode.Multiply,
            factors: new(new(120, 30, 20, 1), Vector4.Zero));
        var texel = SrgbToLinear(new Vector3(220 / 255f, 240 / 255f, 128 / 255f));
        var morphed = texel * new Vector3(120, 30, 20);
        var direct = SrgbToLinear(Color) * morphed * SrgbToLinear(new Vector3(210 / 255f, 230 / 255f, 250 / 255f)) * 1.05f;
        Assert.True(direct.X > 1, "The oracle must observe positive HDR in linear space.");
        AssertPixel(session.Capture(hdr, Width, Height, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, .5f)),
            LinearToSrgb(GradeSaturation(direct, .5f)));
        var signed = Surface(Color, textured: true, sphere: OriginalSphereMode.None,
            factors: new(new(-.5f, 1, 1, 1), Vector4.Zero));
        var clampedSigned = Vector3.Max(texel * new Vector3(-.5f, 1, 1), Vector3.Zero);
        var signedDirect = SrgbToLinear(Color) * clampedSigned * 1.05f;
        AssertPixel(session.Capture(signed, Width, Height, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, .5f)),
            LinearToSrgb(GradeSaturation(signedDirect, .5f)));
    }

    [Fact, Trait("Category", "Gpu")]
    public void ActualNearOcclusionAllocatesAmbientAfterHsvRatherThanChangingThePaletteHue()
    {
        using var session = new D3D12FrameSession();
        var vertices = new List<SceneVertex>(); var indices = new List<uint>(); var materials = new List<SceneMaterial>();
        void Add(float left, float right, float bottom, float top, float z)
        {
            uint first = (uint)vertices.Count; int start = indices.Count;
            vertices.AddRange([new(new(left, bottom, z), -Vector3.UnitZ, Vector2.Zero), new(new(right, bottom, z), -Vector3.UnitZ, Vector2.Zero),
                new(new(right, top, z), -Vector3.UnitZ, Vector2.Zero), new(new(left, top, z), -Vector3.UnitZ, Vector2.Zero)]);
            indices.AddRange(new uint[] { 0, 2, 1, 0, 3, 2 }.Select(i => i + first));
            materials.Add(new("independent near-occlusion geometry", start, 6, new(.1f, .1f, .1f, 1), Vector3.Zero, Vector3.Zero, 1));
        }
        Add(-.7f, .7f, -.7f, .7f, 0);
        Add(-1.7f, -.05f, -1.7f, 1.7f, -.2f); Add(.05f, 1.7f, -1.7f, 1.7f, -.2f);
        Add(-.05f, .05f, -1.7f, -.05f, -.2f); Add(-.05f, .05f, .05f, 1.7f, -.2f);
        var diffuse = new Vector3(.4f, .3f, .2f); var ambient = new Vector3(.1f, .2f, .3f);
        OriginalFrameScene Frame(bool probe)
        {
            var rows = materials.ToArray(); rows[0] = rows[0] with { Diffuse = new(probe ? new(.9f) : diffuse, 1), Ambient = probe ? Vector3.One : ambient };
            var scene = new SceneSnapshot(vertices.ToArray(), indices.ToArray(), rows,
                camera: new(new(0, 0, -6), Vector3.Zero, Vector3.UnitY, 4.5f, .1f, 30), lightDirection: -Vector3.UnitZ);
            return new(new(scene, Enumerable.Repeat(new OriginalStyleMaterialBinding(Vector3.One, DoubleSided: true), rows.Length),
                new(new(.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)), options: Options());
        }
        var gi = new RayGiOptions(LightingMode.SoftwareRayTracing, Strength: 0, SamplesPerPixel: 256, Seed: 17,
            MaxRayDistance: 50, RayEpsilon: .001f, DirectScale: 0, OcclusionStrength: 1, OcclusionRadius: 1);
        string[] families = [T8cTestHelpers.WutheringStyleId, T8cTestHelpers.MmdStyleId, T8cTestHelpers.MmdStyleId, T8cTestHelpers.MmdStyleId, T8cTestHelpers.MmdStyleId];
        var probe = session.Capture(Frame(true), Width, Height, gi, surfaceStyles: T8cTestHelpers.CreateDirectMap(families));
        // A white, all-ambient probe measures only the existing transport opacity.
        // Geometry, normals, raw coverage and seed are identical to the color test.
        float probeAlbedo = SrgbToLinear(.9f);
        float probeShare = 1f / (1f + probeAlbedo * .2f);
        float probeDirect = probeAlbedo * 1.05f;
        float probeLit = SrgbToLinear(Pixel(probe)[0] / 255f);
        float occlusion = Math.Clamp((1f - probeLit / probeDirect) / probeShare, 0f, 1f);
        Assert.True(occlusion > .75f, "The test requires actual near secondary hits.");
        var map = T8cTestHelpers.CreateDirectMap(families, [new(PmxMaterialTreatment: new(.5f)), new(), new(), new(), new()]);
        var color = Frame(false);
        var albedoLin = SrgbToLinear(diffuse);
        var ambLin = SrgbToLinear(ambient);
        float ambLuma = Luma(ambLin), albedoLuma = Luma(albedoLin);
        float share = ambLuma / MathF.Max(ambLuma + albedoLuma * .2f, 1e-4f);
        var direct = albedoLin * 1.05f;
        var off = session.Capture(color, Width, Height, surfaceStyles: map);
        var on = session.Capture(color, Width, Height, gi, surfaceStyles: map);
        AssertPixel(off, LinearToSrgb(GradeSaturation(direct, .5f)));
        AssertPixel(on, LinearToSrgb(GradeSaturation(direct * (1f - share * occlusion), .5f)));
        AssertCoverage(off, on);
    }

    [Theory, MemberData(nameof(Families))]
    [Trait("Category", "Gpu")]
    public void NativeAndActualGiUseTheTreatedEndpointAndWarmParameterChangesAddNoReadbacksOrPipelines(string family)
    {
        using var session = new D3D12FrameSession();
        var frame = Bounce(); var map = T8cTestHelpers.CreateDirectMap([family, T8cTestHelpers.MmdStyleId],
            [new(PmxMaterialTreatment: new(.5f)), new()]);
        var albedo = SrgbToLinear(new Vector3(.4f, .24f, .16f));
        var lit = albedo * 1.05f;
        var dark = albedo * SrgbToLinear(Toon) * .92f;
        var budget = lit - dark;
        var options = new RayGiOptions(LightingMode.SoftwareRayTracing, Strength: 20, SamplesPerPixel: 32, Seed: 17,
            MaxRayDistance: 50, RayEpsilon: .001f, DirectionalLightDirection: Vector3.UnitZ,
            DirectionalIrradiance: Vector3.Zero, DirectScale: 0, OcclusionStrength: 0, Composition: RayGiComposition.ToonPalette);
        var plain = session.Capture(frame, Width, Height, surfaceStyles: map);
        var bounce = session.Capture(frame, Width, Height, options, surfaceStyles: map);
        AssertPixel(plain, LinearToSrgb(GradeSaturation(dark, .5f)));
        var bounceLin = SrgbToLinear(new Vector3(Pixel(bounce)[0] / 255f, Pixel(bounce)[1] / 255f, Pixel(bounce)[2] / 255f));
        var plainLin = SrgbToLinear(new Vector3(Pixel(plain)[0] / 255f, Pixel(plain)[1] / 255f, Pixel(plain)[2] / 255f));
        Assert.True(Pixel(bounce)[0] > Pixel(plain)[0] + 5, "Actual GI bounce must visibly illuminate the treated receiver.");
        Assert.InRange(bounceLin.X - plainLin.X, .005f, GradeSaturation(lit, .5f).X - plainLin.X + .01f);
        var native = new OriginalFrameScene(frame.Surface, options: frame.Options, materials: frame.Materials,
            lighting: new([new NativeSceneLight(Guid.NewGuid(), "ordinary fill", SceneLightKind.Directional, Vector3.Zero,
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), Vector3.One, .45f, 30, CastShadows: false)]));
        var direct = session.Capture(native, Width, Height, surfaceStyles: map);
        var combined = session.Capture(native, Width, Height, options, surfaceStyles: map);
        Assert.True(Pixel(direct)[0] > Pixel(plain)[0] + 5, "Native direct light must visibly illuminate the treated receiver.");
        Assert.True(Pixel(combined)[0] > Pixel(direct)[0] + 2, "The shared endpoint must still receive actual GI.");
        var combinedLin = SrgbToLinear(new Vector3(Pixel(combined)[0] / 255f, Pixel(combined)[1] / 255f, Pixel(combined)[2] / 255f));
        Assert.True(combinedLin.X <= GradeSaturation(lit, .5f).X + .01f, "PreservePaletteBands must respect the treated palette ceiling.");
        AssertCoverage(plain, bounce); AssertCoverage(direct, combined);
        var warm = session.Statistics!; long readbacks = session.Runtime.Readbacks;
        for (int i = 0; i < 4; i++)
        {
            var changed = T8cTestHelpers.CreateDirectMap(map.StyleIds,
                [new(PmxMaterialTreatment: new(.5f + i * .1f, 1 + i * .05f)), new()]);
            using var output = session.Render(native, Width, Height, options, surfaceStyles: changed);
            Assert.Equal(0, output.Statistics.ReadbackCount);
            Assert.Equal(warm.ShaderCompilations, output.Statistics.ShaderCompilations);
            Assert.Equal(warm.PipelineCreations, output.Statistics.PipelineCreations);
            Assert.InRange(output.Statistics.CachedResources, 0, warm.CachedResources + 2);
        }
        Assert.Equal(readbacks, session.Runtime.Readbacks);
    }

    private static OriginalFrameScene Surface(Vector3 rgb, Vector3? normal = null, bool outside = false,
        CharacterToonResponse? response = null, bool textured = false, OriginalSphereMode sphere = OriginalSphereMode.None,
        bool straight = false, bool transparent = false, bool morph = false, OriginalTextureFactor? factors = null)
    {
        var vertices = Quad(normal ?? -Vector3.UnitZ);
        var scene = new SceneSnapshot(vertices, [0, 2, 1, 0, 3, 2],
            [new("explicit ordinary PMX", 0, 6, new(rgb, transparent ? .6f : 1), Vector3.Zero, Vector3.Zero, 1, textured ? 0 : -1)],
            [new("authored diffuse", 1, 1, [220, 240, 128, transparent ? (byte)200 : (byte)255]),
                new("authored sphere", 1, 1, [210, 230, 250, transparent ? (byte)220 : (byte)255])],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, .1f, 30),
            lightDirection: normal.HasValue ? Vector3.UnitX : -Vector3.UnitZ,
            additionalUvs: sphere == OriginalSphereMode.SubTexture ? new SceneAdditionalUvs(1,
                Enumerable.Repeat(new SceneAdditionalUvVertex(new(.25f, .25f, 0, 0), default, default, default), 4).ToArray()) : null);
        var binding = new OriginalStyleMaterialBinding(Toon, sphere == OriginalSphereMode.None ? -1 : 1, sphere, true)
        {
            TextureFactors = OriginalMaterialTextureFactors.Identity with
            {
                Diffuse = factors ?? (morph ? new(new(.8f, .7f, .6f, 1), new(.1f, .05f, .02f, 0)) : OriginalMaterialTextureFactors.Identity.Diffuse),
                Toon = sphere == OriginalSphereMode.SubTexture ? new(new(1, 1, 1, .4f), Vector4.Zero) : OriginalMaterialTextureFactors.Identity.Toon,
            },
        };
        return new(new(scene, [binding], new(new(.602f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: Options() with { AlphaOutput = straight ? FrameAlphaOutput.Straight : FrameAlphaOutput.LegacyMax,
                SelfShadow = outside ? new(Matrix4x4.CreateTranslation(3, 0, 0), 32, 32, false, false,
                    OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual) : null },
            materials: [new(false, false, false) { CharacterToonResponse = response }]);
    }

    private static OriginalFrameScene Bounce()
    {
        var source = D3D12RayGiTests.Bounce(); var mesh = source.Surface.Snapshot;
        var vertices = mesh.Vertices.ToArray();
        for (int i = 0; i < 4; i++) vertices[i] = vertices[i] with { Normal = DarkNormal };
        var materials = mesh.Materials.ToArray();
        materials[0] = materials[0] with { Diffuse = new(.4f, .24f, .16f, 1), Ambient = Vector3.Zero, Specular = Vector3.Zero };
        materials[1] = materials[1] with { Emission = new(10) };
        var scene = new SceneSnapshot(vertices, mesh.Indices, materials, mesh.Textures, mesh.World, mesh.Camera, Vector3.UnitX);
        return new(new(scene, [new(Toon), source.Surface.Materials[1]],
            new(new(.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)), options: Options(),
            materials: [new(false, false, false) { GiToonResponseOverride = RayGiToonResponse.PreservePaletteBands }, new(false, false, false)]);
    }

    private static Vector3 GradeSaturation(Vector3 colorLinear, float saturation)
    {
        var safeLin = Vector3.Max(colorLinear, Vector3.Zero);
        float peakLin = MathF.Max(safeLin.X, MathF.Max(safeLin.Y, safeLin.Z));
        if (peakLin <= 1e-6f) return Vector3.Zero;
        float hdrScale = MathF.Max(peakLin, 1f);
        var srgb = LinearToSrgb(safeLin / hdrScale);
        float value = MathF.Max(srgb.X, MathF.Max(srgb.Y, srgb.Z));
        if (value <= 1e-5f) return Vector3.Zero;
        var pigment = srgb / value;
        float chroma = 1f - MathF.Min(pigment.X, MathF.Min(pigment.Y, pigment.Z));
        if (chroma > 1e-5f && MathF.Abs(saturation - 1f) > 1e-4f)
            pigment = Vector3.One + (pigment - Vector3.One) * MathF.Min(saturation, 1f / chroma);
        return Vector3.Max(SrgbToLinear(Vector3.Clamp(pigment * value, Vector3.Zero, Vector3.One)) * hdrScale, Vector3.Zero);
    }
    private static float SrgbToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    private static Vector3 SrgbToLinear(Vector3 v) => new(SrgbToLinear(v.X), SrgbToLinear(v.Y), SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
    private static Vector3 LinearToSrgb(Vector3 v) => new(LinearToSrgb(v.X), LinearToSrgb(v.Y), LinearToSrgb(v.Z));
    private static float Luma(Vector3 c) => c.X * .2126f + c.Y * .7152f + c.Z * .0722f;

    // Conventional six-sector conversion is deliberately independent of the
    // generated shader's max/chroma affine identity. Preserve HDR V throughout.
    private static Vector3 HsvOracle(Vector3 rgb, float multiplier)
    {
        if (multiplier == 1 || MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z)) < 0) return rgb;
        float value = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
        float minimum = MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z)), chroma = value - minimum;
        if (chroma == 0) return rgb;
        float hue = value == rgb.X ? (rgb.Y - rgb.Z) / chroma : value == rgb.Y ? 2 + (rgb.Z - rgb.X) / chroma : 4 + (rgb.X - rgb.Y) / chroma;
        if (hue < 0) hue += 6;
        float saturation = Math.Clamp(chroma / value * multiplier, 0, 1);
        int sector = (int)MathF.Floor(hue); float f = hue - sector;
        float p = value * (1 - saturation), q = value * (1 - saturation * f), t = value * (1 - saturation * (1 - f));
        return sector switch { 0 => new(value, t, p), 1 => new(q, value, p), 2 => new(p, value, t),
            3 => new(p, q, value), 4 => new(t, p, value), _ => new(value, p, q) };
    }

    private static float Band(string family, float dot, float threshold, float width)
    {
        float h = Math.Clamp(dot * .5f + .5f, 0, 1);
        return family switch
        {
            T8cTestHelpers.StarRailStyleId => Smooth(threshold - width, threshold, h),
            T8cTestHelpers.WutheringStyleId => Smooth(threshold * 2 - 1 - width * .5f, threshold * 2 - 1 + width * .5f, dot),
            T8cTestHelpers.EndfieldStyleId => .5f * Smooth(threshold - width * 1.25f, threshold - width * .75f, h)
                + .5f * Smooth(threshold + width * .75f, threshold + width * 1.25f, h),
            _ => throw new ArgumentOutOfRangeException(nameof(family)),
        };
    }

    private static float Smooth(float lower, float upper, float value)
    { float t = Math.Clamp((value - lower) / (upper - lower), 0, 1); return t * t * (3 - 2 * t); }
    private static OriginalFrameOptions Options() => new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero)
    {
        ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
            LightingFeedback: ModernV2TestOptions.NeutralFeedback,
            Shadow: new(EnablePerCharacterShadow: false, EnableSceneCsm: false, EnableContactShadow: false)),
    };
    private static SceneVertex[] Quad(Vector3 normal) => [new(new(-.8f, -.6f, 0), normal, new(.25f)), new(new(.8f, -.6f, 0), normal, new(.25f)),
        new(new(.8f, .6f, 0), normal, new(.25f)), new(new(-.8f, .6f, 0), normal, new(.25f))];
    private static D3D12SurfaceStyleMap Map(string family, float? saturation = null, float width = 1)
        => T8cTestHelpers.CreateDirectMap([family], [new(PmxMaterialTreatment: saturation.HasValue ? new(saturation.Value, width) : null)]);
    private static byte[] Pixel(RenderedFrame frame) => frame.Rgba.AsSpan((Height / 2 * Width + Width / 2) * 4, 4).ToArray();
    private static byte[] PixelAt(RenderedFrame frame, int x, int y) => frame.Rgba.AsSpan((y * Width + x) * 4, 4).ToArray();
    private static void AssertPixel(RenderedFrame frame, Vector3 rgb, float alpha = 1)
    {
        var pixel = Pixel(frame); var expected = Vector4.Clamp(new(rgb, alpha), Vector4.Zero, Vector4.One);
        for (int channel = 0; channel < 4; channel++)
            Assert.True(Math.Abs(pixel[channel] - expected[channel] * 255) <= 1.1f,
                $"channel {channel}: actual=({string.Join(',', pixel)}), expected={expected} * 255");
    }
    private static void AssertCoverage(RenderedFrame a, RenderedFrame b)
    { for (int i = 3; i < a.Rgba.Length; i += 4) Assert.Equal(a.Rgba[i], b.Rgba[i]); }
    private static byte[] Compile(string family, string moduleId = "default")
        => T8cTestHelpers.CompilePluginV2Surface(family, moduleId);
}
