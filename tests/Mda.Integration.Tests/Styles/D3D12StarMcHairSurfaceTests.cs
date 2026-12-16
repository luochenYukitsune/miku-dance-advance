// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Xunit;

using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

/// <summary>Independent numerical fixtures for the explicitly selected Star A / MC
/// light-response scalar. PMX specular is the MDA palette adapter, not source emission.</summary>
[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12StarMcHairSurfaceTests
{
    private const int Width = 129, Height = 97;
    private static readonly Vector3 Specular = new(.8f, .4f, .2f);

    [Theory, InlineData(T8cTestHelpers.StarRailStyleId), InlineData(T8cTestHelpers.WutheringStyleId)]
    [Trait("Category", "SlowShaderCompile")]
    public void AllTwentyFourVariantsCompileWithSeparateResourcesAndOneLightDrivenHighlight(string family)
    {
        var shader = T8cTestHelpers.CompilePluginV2Surface(family, "hair");
        Assert.Equal(new byte[] { 68, 88, 66, 67 }, shader[..4]);
        string source = T8cTestHelpers.GetPluginV2SurfaceSource(family, "hair");
        Assert.Contains("MdaV2EvaluateSurface", source, StringComparison.Ordinal);
        string helperName = family == T8cTestHelpers.StarRailStyleId ? "StarRailV2SamplePluginLevel" : "WutheringV2SamplePluginLevel";
        Assert.Contains(helperName, source, StringComparison.Ordinal);
    }

    [Theory, InlineData(T8cTestHelpers.StarRailStyleId), InlineData(T8cTestHelpers.WutheringStyleId)]
    [Trait("Category", "Gpu")]
    public void FixedViewLightSweepMatchesMapRangeAndDistinguishesStarRampFromMcAndHalfVector(string family)
    {
        using var session = new D3D12FrameSession();
        var binding = T8cTestHelpers.StarMcHairBinding(family, 0, 1, highlightCoefficient: .15f,
            highlightBrightness: 2, shadowCoefficient: .25f, shadowSoftness: .7f);
        var zero = WithZeroIntensity(binding);
        var increments = new List<float>();
        foreach (float d in new[] { .2f, .4f, .6f, .85f, 1f })
        {
            var light = new Vector3(MathF.Sqrt(1 - d * d), 0, -d);
            var frame = Frame([0, 0, 128, 9], [166, 18, 37, 81], light: light);
            var actual = session.Capture(frame, Width, Height, surfaceStyles: Map(family, binding));
            var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(family, zero));
            var expected = BoundedHairOracle(family, baseline, binding, 128 / 255d, 166 / 255d, d);
            AssertIncrement(baseline, actual, expected);
            increments.Add(Pixel(actual)[0] - Pixel(baseline)[0]);
        }
        Assert.True(increments.Max() - increments.Min() > 8, "The fixture must exercise the light-response boundary.");
        // Fixed light and flat UV data keep the selected response independent of
        // the viewing half-vector. Use each view's own zero-intensity reference.
        byte[]? previous = null;
        foreach (var eye in new[] { new Vector3(0, 0, -5), new Vector3(3, 0, -5), new Vector3(-3, 1, -5) })
        {
            var frame = Frame([0, 0, 128, 9], [166, 18, 37, 81], eye: eye);
            var actual = session.Capture(frame, Width, Height, surfaceStyles: Map(family, binding));
            var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(family, zero));
            AssertIncrement(baseline, actual, BoundedHairOracle(family, baseline, binding, 128 / 255d, 166 / 255d, 1));
            var increment = Pixel(actual).Zip(Pixel(baseline), (a, b) => (byte)(a - b)).Take(3).ToArray();
            if (previous is not null) Assert.Equal(previous, increment);
            previous = increment;
        }
    }

    [Theory, InlineData(T8cTestHelpers.StarRailStyleId), InlineData(T8cTestHelpers.WutheringStyleId)]
    [Trait("Category", "Gpu")]
    public void CoefficientClampBrightnessAndFinalPaletteSaturationDoNotAddTheOldLobe(string family)
    {
        using var session = new D3D12FrameSession();
        var frame = Frame([20, 91, 128, 0], [255, 0, 0, 255]);
        foreach (var parameters in new (float C, float B, float I)[] { (0f, -1f, .1f), (.8f, 0f, .1f), (.8f, 10f, .1f), (1f, 10f, 2f) })
        {
            var binding = T8cTestHelpers.StarMcHairBinding(family, 0, 1, highlightCoefficient: parameters.C,
                highlightBrightness: parameters.B, intensity: parameters.I);
            var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(family, WithZeroIntensity(binding)));
            var actual = session.Capture(frame, Width, Height, surfaceStyles: Map(family, binding));
            AssertIncrement(baseline, actual, BoundedHairOracle(family, baseline, binding, 128 / 255d, 1, 1));
            if (parameters.B == -1) Assert.Equal(baseline.Rgba, actual.Rgba);
        }
        // k=0 suppresses every selected response even at NdotH=1. The ordinary
        // shader remains distinct on Role=Hair, while intensity=0 matches baseline.
        var zero = T8cTestHelpers.StarMcHairBinding(family, 0, 1);
        var black = Frame([0, 200, 0, 255], [255, 0, 0, 255]);
        Assert.Equal(session.Capture(black, Width, Height, surfaceStyles: Map(family, WithZeroIntensity(zero))).Rgba,
            session.Capture(black, Width, Height, surfaceStyles: Map(family, zero)).Rgba);
        Assert.NotEqual(Pixel(session.Capture(black, Width, Height, surfaceStyles: T8cTestHelpers.CreateDirectMap([family],
                [new(D3D12CharacterMaterialRole.Hair, PmxMaterialTreatment: new(HairHighlightStrength: .3f))]))),
            Pixel(session.Capture(black, Width, Height, surfaceStyles: Map(family, zero))));
        var zeroSpec = Frame([255, 255, 255, 255], [255, 255, 255, 255], specular: Vector3.Zero);
        Assert.True(Pixel(session.Capture(zeroSpec, Width, Height, surfaceStyles: Map(family, zero)))[0]
            > Pixel(session.Capture(zeroSpec, Width, Height, surfaceStyles: Map(family, WithZeroIntensity(zero))))[0]);
    }

    [Theory, InlineData(T8cTestHelpers.StarRailStyleId), InlineData(T8cTestHelpers.WutheringStyleId)]
    [Trait("Category", "Gpu")]
    public void SeparateHighlightAndShadowImagesUseExplicitLinearRepeatAndShadowSoftness(string family)
    {
        using var session = new D3D12FrameSession();
        byte[] highlight = [11, 91, 8, 255, 31, 81, 247, 32, 51, 71, 118, 64, 71, 61, 198, 128];
        byte[] shadow = [241, 5, 41, 13, 17, 15, 51, 23, 83, 25, 61, 33, 191, 35, 71, 43];
        const float d = .4f;
        var light = new Vector3(MathF.Sqrt(1 - d * d), 0, -d);
        foreach (float softness in new[] { .2f, .8f })
        foreach (var uv in new[] { new Vector2(.23f, .42f), new Vector2(1.23f, -.58f), new Vector2(-.08f, 1.07f) })
        {
            var binding = T8cTestHelpers.StarMcHairBinding(family, 0, 1, highlightBrightness: 2,
                shadowCoefficient: .7f, shadowSoftness: softness);
            var frame = Frame(highlight, shadow, uv: uv, textureWidth: 2, textureHeight: 2, light: light);
            var actual = session.Capture(frame, Width, Height, surfaceStyles: Map(family, binding));
            var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(family, WithZeroIntensity(binding)));
            AssertIncrement(baseline, actual, BoundedHairOracle(family, baseline, binding, LinearChannel(highlight, uv, 2), LinearChannel(shadow, uv, 0), d));
        }
    }

    [Theory, InlineData("Blue"), InlineData("Alpha")]
    [Trait("Category", "Gpu")]
    public void McCanExplicitlySelectBlueOrNumericalAlphaWithoutChangingCoverage(string channel)
    {
        using var session = new D3D12FrameSession();
        var binding = T8cTestHelpers.StarMcHairBinding(T8cTestHelpers.WutheringStyleId, 0, 1, channel);
        var frame = Frame([0, 0, 51, 204], [255, 0, 0, 0]);
        var actual = session.Capture(frame, Width, Height, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, binding));
        var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, WithZeroIntensity(binding)));
        AssertIncrement(baseline, actual, BoundedHairOracle(T8cTestHelpers.WutheringStyleId, baseline, binding, (channel == "Blue" ? 51 : 204) / 255d, 1, 1));
        Assert.Equal(255, Pixel(actual)[3]);
    }

    [Theory, InlineData(T8cTestHelpers.StarRailStyleId, false), InlineData(T8cTestHelpers.StarRailStyleId, true)]
    [InlineData(T8cTestHelpers.WutheringStyleId, false), InlineData(T8cTestHelpers.WutheringStyleId, true)]
    [Trait("Category", "Gpu")]
    public void OriginalCAndOutsideProjectionRetainTheirExistingComposition(string family, bool outside)
    {
        using var session = new D3D12FrameSession();
        const float d = .175f;
        var normal = new Vector3(d, 0, -MathF.Sqrt(1 - d * d));
        var binding = T8cTestHelpers.StarMcHairBinding(family, 0, 1, shadowCoefficient: .5f, shadowSoftness: 1);
        var frame = Frame([0, 0, 128, 255], [255, 0, 0, 255], normal: normal, light: Vector3.UnitX, outside: outside);
        var actual = session.Capture(frame, Width, Height, surfaceStyles: Map(family, binding));
        var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(family, WithZeroIntensity(binding)));
        AssertIncrement(baseline, actual, BoundedHairOracle(family, baseline, binding, 128 / 255d, 1, d));
    }

    [Theory, InlineData(false), InlineData(true)]
    [Trait("Category", "Gpu")]
    public void ProjectedShadowContrastStillAttenuatesTheSelectedHighlight(bool pcsm)
    {
        using var session = new D3D12FrameSession();
        foreach (var family in Families())
        {
            var binding = T8cTestHelpers.StarMcHairBinding(family, 0, 1);
            var unshadowed = Frame([0, 0, 128, 255], [255, 0, 0, 255]);
            var unBase = session.Capture(unshadowed, Width, Height, surfaceStyles: Map(family, WithZeroIntensity(binding)));
            var unLit = session.Capture(unshadowed, Width, Height, surfaceStyles: Map(family, binding));
            AssertIncrement(unBase, unLit, BoundedHairOracle(family, unBase, binding, 128 / 255d, 1, 1));

            var shadowed = Frame([0, 0, 128, 255], [255, 0, 0, 255], caster: pcsm ? "pcsm" : "csm");
            string[] fams = [family, T8cTestHelpers.MmdStyleId];
            var mapBase = T8cTestHelpers.CreateDirectMap(fams, [T8cTestHelpers.MaterialWithBinding(family, WithZeroIntensity(binding), D3D12CharacterMaterialRole.Hair, frame: shadowed), new()]);
            var mapLit = T8cTestHelpers.CreateDirectMap(fams, [T8cTestHelpers.MaterialWithBinding(family, binding, D3D12CharacterMaterialRole.Hair, frame: shadowed), new()]);
            var shBase = session.Capture(shadowed, Width, Height, surfaceStyles: mapBase);
            var shLit = session.Capture(shadowed, Width, Height, surfaceStyles: mapLit);
            float shadowVis = pcsm ? 0f : .22f;
            AssertIncrement(shBase, shLit, BoundedHairOracle(family, shBase, binding, 128 / 255d, 1, 1, shadowVis));
            Assert.True(Pixel(unLit)[0] - Pixel(unBase)[0] > Pixel(shLit)[0] - Pixel(shBase)[0] + 10);
        }
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    [Trait("Category", "Gpu")]
    public void NativeGiRootsUseTheNumericResponseAndWarmParameterChangesKeepBoundedCachesWithoutReads(bool native, bool gi)
    {
        using var session = new D3D12FrameSession();
        var options = gi ? new RayGiOptions(LightingMode.SoftwareRayTracing, SamplesPerPixel: 4, Seed: 17,
            Composition: RayGiComposition.ToonPalette) : null;
        foreach (var family in Families())
        {
            var binding = T8cTestHelpers.StarMcHairBinding(family, 0, 1);
            var frame = Frame([0, 77, 128, 0], [255, 1, 2, 0], native: native);
            var actual = session.Capture(frame, Width, Height, options, surfaceStyles: Map(family, binding));
            var baseline = session.Capture(frame, Width, Height, options, surfaceStyles: Map(family, WithZeroIntensity(binding)));
            AssertIncrement(baseline, actual, BoundedHairOracle(family, baseline, binding, 128 / 255d, 1, 1));
            var warm = session.Statistics!; long readbacks = session.Runtime.Readbacks;
            for (int i = 0; i < 8; i++)
            {
                using var rendered = session.Render(frame, Width, Height, options,
                    surfaceStyles: Map(family, T8cTestHelpers.StarMcHairBinding(family, 0, 1, highlightBrightness: -1 + i, intensity: .03f + i * .01f)));
                Assert.Equal(0, rendered.Statistics.ReadbackCount);
                Assert.Equal(warm.ShaderCompilations, rendered.Statistics.ShaderCompilations);
                Assert.Equal(warm.PipelineCreations, rendered.Statistics.PipelineCreations);
                Assert.InRange(rendered.Statistics.CachedResources, 0, warm.CachedResources + 2);
            }
            Assert.Equal(readbacks, session.Runtime.Readbacks);
        }
    }

    [Theory, InlineData(false, false), InlineData(true, false), InlineData(false, true), InlineData(true, true)]
    [Trait("Category", "Gpu")]
    public void NumericalMasksPreserveMorphSphereSubTextureAndStraightCoverage(bool straight, bool sub)
    {
        using var session = new D3D12FrameSession();
        foreach (var family in Families())
        {
            var frame = Frame([128, 255, 255, 0], [255, 0, 0, 255], transparent: true, straight: straight, sub: sub, sphere: !sub);
            var ordinary = session.Capture(frame, Width, Height, surfaceStyles: Map(family, null));
            var binding = T8cTestHelpers.StarMcHairBinding(family, 2, 3);
            var selected = session.Capture(frame, Width, Height, surfaceStyles: Map(family, binding));
            for (int i = 3; i < ordinary.Rgba.Length; i += 4) Assert.Equal(ordinary.Rgba[i], selected.Rgba[i]);
            var changedUnused = Frame([0, 0, 255, 255], [255, 255, 255, 0], transparent: true, straight: straight, sub: sub, sphere: !sub);
            Assert.Equal(selected.Rgba, session.Capture(changedUnused, Width, Height, surfaceStyles: Map(family, binding)).Rgba);
            Assert.Equal(ordinary.Rgba, session.Capture(frame, Width, Height, surfaceStyles: Map(family, null)).Rgba);
            Assert.InRange(Pixel(selected)[3], 15, 64);
            if (family == T8cTestHelpers.WutheringStyleId)
            {
                var alpha = session.Capture(frame, Width, Height, surfaceStyles: Map(family, T8cTestHelpers.StarMcHairBinding(family, 2, 3, "Alpha")));
                for (int i = 3; i < alpha.Rgba.Length; i += 4) Assert.Equal(selected.Rgba[i], alpha.Rgba[i]);
                Assert.NotEqual(Pixel(selected), Pixel(alpha));
            }
        }
    }

    [Theory, InlineData(false, false, false), InlineData(true, false, false)]
    [InlineData(false, true, false), InlineData(true, true, false)]
    [InlineData(false, false, true), InlineData(true, false, true)]
    [InlineData(false, true, true), InlineData(true, true, true)]
    [Trait("Category", "Gpu")]
    public void AllFamiliesFaceAndBothNewHairDrawsInitializeIndependentRoots(bool both, bool native, bool gi)
    {
        using var session = new D3D12FrameSession();
        var source = Frame([0, 0, 128, 255], [255, 0, 0, 255], native: native);
        var old = source.Surface.Snapshot;
        const int count = 7;
        var vertices = new List<SceneVertex>();
        for (int i = 0; i < count; i++)
            vertices.AddRange(old.Vertices.ToArray().Select(v => v with { Position = new(v.Position.X, v.Position.Y * .12f + .72f - i * .24f, 0) }));
        var indices = Enumerable.Range(0, count).SelectMany(i => new[] { 0, 2, 1, 0, 3, 2 }.Select(x => (uint)(x + i * 4))).ToArray();
        var materials = Enumerable.Range(0, count).Select(i => old.Materials[0] with { StartIndex = i * 6 }).ToArray();
        var textures = old.Textures.Concat(new SceneTexture[] { new("original face RGB", 1, 1, [255, 255, 255, 0]),
            new("original face GA", 1, 1, [0, 255, 0, 255]), new("original hair mask", 1, 1, [128, 0, 255, 0]) }).ToArray();
        var scene = new SceneSnapshot(vertices.ToArray(), indices, materials, textures, camera: old.Camera, lightDirection: old.LightDirection);
        var frame = new OriginalFrameScene(new(scene, Enumerable.Repeat(source.Surface.Materials[0] with { DoubleSided = both }, count).ToArray(), source.Surface.Profile),
            options: source.Options, lighting: source.Lighting);
        string[] families = [T8cTestHelpers.MmdStyleId, T8cTestHelpers.EndfieldStyleId, T8cTestHelpers.StarRailStyleId,
            T8cTestHelpers.StarRailStyleId, T8cTestHelpers.WutheringStyleId, T8cTestHelpers.EndfieldStyleId, T8cTestHelpers.StarRailStyleId];
        D3D12CharacterMaterialStyle[] ordinary = [
            new(),
            T8cTestHelpers.MaterialWithBinding(T8cTestHelpers.EndfieldStyleId, T8cTestHelpers.EndfieldFaceSdfBinding(2, 3, -Vector3.UnitZ, Vector3.UnitX), D3D12CharacterMaterialRole.Face, 1, 1, frame: frame),
            T8cTestHelpers.MaterialWithBinding(T8cTestHelpers.StarRailStyleId, T8cTestHelpers.StarMcHairBinding(T8cTestHelpers.StarRailStyleId, 4, 1), D3D12CharacterMaterialRole.Hair, frame: frame),
            new(), new(), new(), new()
        ];
        var selected = ordinary.ToArray();
        selected[3] = T8cTestHelpers.MaterialWithBinding(T8cTestHelpers.StarRailStyleId, T8cTestHelpers.StarMcHairBinding(T8cTestHelpers.StarRailStyleId, 0, 1), D3D12CharacterMaterialRole.Hair, frame: frame);
        selected[4] = T8cTestHelpers.MaterialWithBinding(T8cTestHelpers.WutheringStyleId, T8cTestHelpers.StarMcHairBinding(T8cTestHelpers.WutheringStyleId, 0, 1, "Alpha"), D3D12CharacterMaterialRole.Hair, frame: frame);
        var giOptions = gi ? new RayGiOptions(LightingMode.SoftwareRayTracing, SamplesPerPixel: 4, Seed: 17, Composition: RayGiComposition.ToonPalette) : null;
        var before = session.Capture(frame, Width, Height, giOptions, surfaceStyles: T8cTestHelpers.CreateDirectMap(families, ordinary));
        var after = session.Capture(frame, Width, Height, giOptions, surfaceStyles: T8cTestHelpers.CreateDirectMap(families, selected));
        for (int row = 0; row < count; row++)
        {
            var clip = Vector4.Transform(new Vector4(0, .72f - row * .24f, 0, 1), old.Camera.ViewProjection(Width, Height));
            int y = (int)((.5f - .5f * clip.Y / clip.W) * Height);
            var a = before.Rgba.AsSpan((y * Width + Width / 2) * 4, 4).ToArray();
            var b = after.Rgba.AsSpan((y * Width + Width / 2) * 4, 4).ToArray();
            if (row is 3 or 4) Assert.NotEqual(a, b); else Assert.Equal(a, b);
        }
        for (int i = 3; i < after.Rgba.Length; i += 4) Assert.Equal(before.Rgba[i], after.Rgba[i]);
        Assert.Equal(before.Rgba, session.Capture(frame, Width, Height, giOptions, surfaceStyles: T8cTestHelpers.CreateDirectMap(families, ordinary)).Rgba);
    }

    private static string[] Families() => [T8cTestHelpers.StarRailStyleId, T8cTestHelpers.WutheringStyleId];
    private static D3D12SurfaceStyleMap Map(string family, StyleMaterialBindingData? binding)
        => T8cTestHelpers.CreateSingleBindingMap(family, binding, D3D12CharacterMaterialRole.Hair);

    private static StyleMaterialBindingData WithZeroIntensity(StyleMaterialBindingData binding)
        => binding with { NumberValues = new Dictionary<string, double>(binding.NumberValues!) { ["intensity"] = 0 } };

    private static Vector3 BoundedHairOracle(string family, RenderedFrame baseline, StyleMaterialBindingData binding,
        double highlight, double shadow, double d, float shadowVis = 1f)
    {
        var n = binding.NumberValues!;
        double highlightCoeff = n["highlightCoefficient"];
        double highlightBright = n["highlightBrightness"];
        double shadowCoeff = n["shadowCoefficient"];
        double shadowSoftness = Math.Max(n["shadowSoftness"], .02);
        double intensity = Math.Max(n["intensity"], 0);
        double k = Math.Clamp(highlight + highlightCoeff, 0, 1);
        double edge = 1 - Math.Clamp(shadow * shadowCoeff, 0, 1);
        double x = d * .5 + .5;
        double u = Smooth(edge - shadowSoftness, edge + shadowSoftness * .35, x);
        double q = .05 + .95 * u;
        double f = family == T8cTestHelpers.StarRailStyleId ? Smooth(.58, .92, q) : q;
        double addedBrightness = Math.Clamp(f * k, 0, 1) * (k + highlightBright) * intensity;

        float litFactor = family == T8cTestHelpers.StarRailStyleId
            ? (float)Smooth(.5 - .06, .5, Math.Clamp(x, 0, 1)) * shadowVis
            : (float)Smooth(-.12, .12, d) * shadowVis;
        float litHairGate = (float)Smooth(.20, .65, litFactor);
        var albedo = SrgbToLinear(new Vector3(.04f, .03f, .02f));
        var specBase = Vector3.Max(SrgbToLinear(Specular), albedo * .7f + new Vector3(.15f));
        var rawHairSpec = specBase * (float)(addedBrightness * litHairGate);

        var basePix = Pixel(baseline);
        var direct = SrgbToLinear(new Vector3(basePix[0] / 255f, basePix[1] / 255f, basePix[2] / 255f));
        float shadowGate = (float)Smooth(.16, .62, shadowVis);
        var safeSpec = rawHairSpec * shadowGate;
        float specPeak = MathF.Max(safeSpec.X, MathF.Max(safeSpec.Y, safeSpec.Z));
        if (specPeak <= 1e-5f) return Vector3.Zero;
        float directPeak = MathF.Max(direct.X, MathF.Max(direct.Y, direct.Z));
        float hairHeadroom = float.Lerp(.18f, 1f, Math.Clamp(1.075f - directPeak, 0f, 1f));
        var weighted = safeSpec * hairHeadroom;
        float wPeak = specPeak * hairHeadroom;
        float budget = MathF.Max(1.075f - directPeak, 0f);
        if (budget <= 1e-5f) return Vector3.Zero;
        float compressed = (budget * wPeak) / (wPeak + budget * .60f);
        return weighted * (compressed / MathF.Max(wPeak, 1e-5f));
    }

    private static double Smooth(double e0, double e1, double x)
    { double t = Math.Clamp((x - e0) / (e1 - e0), 0, 1); return t * t * (3 - 2 * t); }

    private static OriginalFrameScene Frame(byte[] highlight, byte[] shadow, Vector3? specular = null, Vector2? uv = null,
        int textureWidth = 1, int textureHeight = 1, Vector3? normal = null, Vector3? light = null, Vector3? eye = null,
        bool outside = false, bool native = false, bool transparent = false, bool straight = false, bool sub = false, bool sphere = false,
        string? caster = null)
    {
        var n = normal ?? -Vector3.UnitZ; var coordinates = uv ?? new(.25f, .25f);
        var vertices = new List<SceneVertex> { new(new(-.8f, -.8f, 0), n, coordinates), new(new(.8f, -.8f, 0), n, coordinates),
            new(new(.8f, .8f, 0), n, coordinates), new(new(-.8f, .8f, 0), n, coordinates) };
        if (caster == "pcsm")
        {
            vertices.AddRange([new(new(-1.8f, -1.8f, -1f), -Vector3.UnitZ, coordinates), new(new(-.2f, -1.8f, -1f), -Vector3.UnitZ, coordinates),
                new(new(-.2f, 1.8f, -1f), -Vector3.UnitZ, coordinates), new(new(-1.8f, 1.8f, -1f), -Vector3.UnitZ, coordinates)]);
            light ??= Vector3.Normalize(new Vector3(-1f, 0f, -1f));
        }
        else if (caster is not null)
        {
            vertices.AddRange([new(new(-1.8f, -1.8f, -4f), -Vector3.UnitZ, coordinates), new(new(1.8f, -1.8f, -4f), -Vector3.UnitZ, coordinates),
                new(new(1.8f, 1.8f, -4f), -Vector3.UnitZ, coordinates), new(new(-1.8f, 1.8f, -4f), -Vector3.UnitZ, coordinates)]);
        }
        uint[] indices = caster is not null ? [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6] : [0, 2, 1, 0, 3, 2];
        var textures = new List<SceneTexture>();
        if (transparent) textures.AddRange([new("original diffuse coverage", 1, 1, [220, 200, 180, 128]),
            new("original sphere coverage", 1, 1, [128, 128, 128, 128])]);
        textures.Add(new("original numerical highlight", textureWidth, textureHeight, highlight));
        textures.Add(new("original numerical shadow", textureWidth, textureHeight, shadow));
        var material = new OriginalStyleMaterialBinding(new(.2f), transparent ? 1 : -1,
            sub ? OriginalSphereMode.SubTexture : sphere ? OriginalSphereMode.Multiply : OriginalSphereMode.None, true);
        if (transparent) material = material with { TextureFactors = OriginalMaterialTextureFactors.Identity with
            { Diffuse = new(new(.8f, .7f, .6f, 1), Vector4.Zero), Toon = new(new(1, 1, 1, .2f), Vector4.Zero) } };
        var additional = sub ? new SceneAdditionalUvs(1, Enumerable.Repeat(new SceneAdditionalUvVertex(new(.25f, .25f, 0, 0), default, default, default), 4).ToArray()) : null;
        var scene = new SceneSnapshot(vertices.ToArray(), indices,
            caster is not null
                ? [new("explicit numerical hair", 0, 6, new(.04f, .03f, .02f, 1), specular ?? Specular, Vector3.Zero, 4, -1),
                    new("shadow caster", 6, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1, -1)]
                : [new("explicit numerical hair", 0, 6, new(.04f, .03f, .02f, transparent ? .5f : 1), specular ?? Specular, Vector3.Zero, 4, transparent ? 0 : -1)],
            textures, camera: new(eye ?? new Vector3(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, .1f, 20), lightDirection: light ?? -Vector3.UnitZ,
            additionalUvs: additional);
        var projection = Matrix4x4.CreateLookAt(new(0, 0, -5), Vector3.Zero, Vector3.UnitY)
            * Matrix4x4.CreateOrthographic(4, 4, .1f, 20);
        return new(new(scene, Enumerable.Repeat(material, caster is not null ? 2 : 1),
                new(new(.602f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero,
                SelfShadow: caster is not null
                    ? new(projection, 64, 64, true, false, OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual)
                    : new(Matrix4x4.CreateScale(.2f) * Matrix4x4.CreateTranslation(outside ? 3 : 0, 0, 0), 32, 32, false, false,
                        OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual),
                AlphaOutput: straight ? FrameAlphaOutput.Straight : FrameAlphaOutput.LegacyMax)
            {
                ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: ModernV2TestOptions.NeutralFeedback,
                    Shadow: new(EnablePerCharacterShadow: caster == "pcsm", EnableSceneCsm: caster == "csm", EnableContactShadow: false)),
            },
            materials: caster is not null
                ? [new(false, true, false), new(true, false, caster == "csm", SurfaceEnabled: caster == "pcsm", ShadowDoubleSided: true)]
                : null,
            lighting: native ? new([new NativeSceneLight(Guid.NewGuid(), "original neutral fill", SceneLightKind.Directional,
                Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), new(.2f), 1, 30, CastShadows: false)]) : null);
    }

    private static void AssertIncrement(RenderedFrame baseline, RenderedFrame actual, Vector3 deltaLin)
    {
        var before = Pixel(baseline); var after = Pixel(actual);
        var baseLin = SrgbToLinear(new Vector3(before[0] / 255f, before[1] / 255f, before[2] / 255f));
        var expected = LinearToSrgb(baseLin + deltaLin) * 255f;
        for (int channel = 0; channel < 3; channel++)
            Assert.InRange(Math.Abs(after[channel] - Math.Clamp(expected[channel], 0f, 255f)), 0, 1.3f);
        for (int i = 3; i < actual.Rgba.Length; i += 4) Assert.Equal(baseline.Rgba[i], actual.Rgba[i]);
    }
    private static float SrgbToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    private static Vector3 SrgbToLinear(Vector3 v) => new(SrgbToLinear(v.X), SrgbToLinear(v.Y), SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
    private static Vector3 LinearToSrgb(Vector3 v) => new(LinearToSrgb(v.X), LinearToSrgb(v.Y), LinearToSrgb(v.Z));
    private static byte[] Pixel(RenderedFrame frame) => frame.Rgba.AsSpan(((Height / 2) * Width + Width / 2) * 4, 4).ToArray();
    private static double LinearChannel(byte[] pixels, Vector2 uv, int channel)
    {
        double x = uv.X * 2 - .5, y = uv.Y * 2 - .5;
        int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y); double fx = x - ix, fy = y - iy, result = 0;
        for (int j = 0; j <= 1; j++) for (int i = 0; i <= 1; i++)
        {
            int px = ((ix + i) % 2 + 2) % 2, py = ((iy + j) % 2 + 2) % 2;
            result += pixels[(py * 2 + px) * 4 + channel] / 255d * (i == 0 ? 1 - fx : fx) * (j == 0 ? 1 - fy : fy);
        }
        return result;
    }
}
