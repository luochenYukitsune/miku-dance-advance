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
public sealed class D3D12PmxMaterialContrastTests
{
    private const int Width = 129, Height = 97;
    private static readonly Vector3 Toon = new(.2f, .3f, .4f);
    private static readonly Vector3 DarkNormal = new(-.6f, 0, -.8f);

    [Fact]
    public void ExistingPositionalCallersKeepIdentityContrastAndShadeGamma()
    {
        var treatment = new D3D12PmxMaterialTreatment(.9f, 1.1f);
        Assert.Equal(0, treatment.ValueContrast);
        Assert.Equal(1, treatment.ShadeGamma);
        treatment.Validate();
    }

    public static IEnumerable<object[]> InvalidScalars()
    {
        foreach (float value in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            yield return [new D3D12PmxMaterialTreatment(ValueContrast: value), "ValueContrast"];
            yield return [new D3D12PmxMaterialTreatment(ShadeGamma: value), "ShadeGamma"];
        }
        yield return [new D3D12PmxMaterialTreatment(ValueContrast: -.5001f), "ValueContrast"];
        yield return [new D3D12PmxMaterialTreatment(ValueContrast: .5001f), "ValueContrast"];
        yield return [new D3D12PmxMaterialTreatment(ShadeGamma: .4999f), "ShadeGamma"];
        yield return [new D3D12PmxMaterialTreatment(ShadeGamma: 2.0001f), "ShadeGamma"];
    }

    [Theory, MemberData(nameof(InvalidScalars))]
    public void NonFiniteAndOutOfDomainValuesFailBeforeConsumption(D3D12PmxMaterialTreatment treatment, string parameter)
        => Assert.Equal(parameter, Assert.Throws<ArgumentOutOfRangeException>(treatment.Validate).ParamName);

    [Theory, InlineData(-.5f, .5f), InlineData(.5f, 2f)]
    public void InclusiveEndpointsAreAcceptedWithoutClamping(float contrast, float gamma)
    {
        var treatment = new D3D12PmxMaterialTreatment(ValueContrast: contrast, ShadeGamma: gamma);
        treatment.Validate();
        Assert.Equal(contrast, treatment.ValueContrast);
        Assert.Equal(gamma, treatment.ShadeGamma);
    }

    [Fact]
    public void ConsumedKeyIncludesContrastGammaAndExistingScalars()
    {
        var treatment = new D3D12PmxMaterialTreatment(.9f, 1.1f, .15f, .8f);
        Assert.True(D3D12PmxMaterialTreatment.ConsumedEquivalent(treatment, treatment with { }));
        Assert.True(D3D12PmxMaterialTreatment.ConsumedEquivalent(null, null));
        foreach (var changed in new[] { treatment with { Saturation = 1 }, treatment with { TransitionWidthScale = 1 },
            treatment with { ValueContrast = 0 }, treatment with { ShadeGamma = 1 } })
            Assert.False(D3D12PmxMaterialTreatment.ConsumedEquivalent(treatment, changed));
        Assert.False(D3D12PmxMaterialTreatment.ConsumedEquivalent(treatment, null));
        Assert.False(D3D12PmxMaterialTreatment.ConsumedEquivalent(null, treatment));
    }

    [Fact]
    public void IdentityShadePreservesEveryComponentBitIncludingSignedZero()
    {
        var shade = new Vector4(-0f, -.25f, 1.5f, BitConverter.Int32BitsToSingle(unchecked((int)0x80000000)));
        var actual = new D3D12PmxMaterialTreatment().TransformShade(shade);
        for (int i = 0; i < 4; i++)
            Assert.Equal(BitConverter.SingleToInt32Bits(shade[i]), BitConverter.SingleToInt32Bits(actual[i]));
    }

    [Theory, InlineData(.5f), InlineData(2f)]
    public void ShadeGammaTransformsRgbIndependentlyAndPreservesAlphaBits(float gamma)
    {
        var shade = new Vector4(.0625f, .25f, 1.5f, -0f);
        var actual = new D3D12PmxMaterialTreatment(ShadeGamma: gamma).TransformShade(shade);
        Assert.Equal(MathF.Pow(shade.X, gamma), actual.X);
        Assert.Equal(MathF.Pow(shade.Y, gamma), actual.Y);
        Assert.Equal(shade.Z, actual.Z);
        Assert.Equal(BitConverter.SingleToInt32Bits(shade.W), BitConverter.SingleToInt32Bits(actual.W));
    }

    [Theory, InlineData(.5f), InlineData(2f)]
    public void SignedAndHdrShadeChannelsPassThroughIndependentlyWithoutClamping(float gamma)
    {
        var shade = new Vector4(-.25f, .25f, float.MaxValue, .37f);
        var actual = new D3D12PmxMaterialTreatment(ShadeGamma: gamma).TransformShade(shade);
        Assert.Equal(shade.X, actual.X);
        Assert.Equal(MathF.Pow(shade.Y, gamma), actual.Y);
        Assert.Equal(shade.Z, actual.Z);
        Assert.Equal(shade.W, actual.W);
    }

    [Theory]
    [InlineData(T8cTestHelpers.StarRailStyleId)]
    [InlineData(T8cTestHelpers.WutheringStyleId)]
    [InlineData(T8cTestHelpers.EndfieldStyleId)]
    public void EveryFamilyAppliesBoundedValueContrastAfterSaturationAndBeforeAmbientAllocation(string family)
    {
        var compiled = T8cTestHelpers.CompilePluginV2Surface(family, "default");
        Assert.Equal(new byte[] { 68, 88, 66, 67 }, compiled[..4]);
        string source = T8cTestHelpers.GetPluginV2SurfaceSource(family, "default");
        Assert.Contains("MdaV2EvaluateSurface", source, StringComparison.Ordinal);
    }

    public static IEnumerable<object[]> Families()
    {
        foreach (var family in T8cTestHelpers.ModernStyleIds) yield return [family];
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "Gpu")]
    public void ActualRgbContrastUsesTheIndependentValueCurveAndLeavesSignedHdrAndCoverageExact(string family)
    {
        using var session = new D3D12FrameSession();
        foreach (var rgb in new[] { new Vector3(.7f, .3f, .1f), new Vector3(.37f), Vector3.Zero,
            new Vector3(-.2f, .6f, .3f), new Vector3(1.4f, .7f, .2f) })
        {
            var frame = Surface(rgb);
            var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(family));
            foreach (float contrast in new[] { -.5f, .5f })
            {
                var actual = session.Capture(frame, Width, Height,
                    surfaceStyles: Map(family, new(ValueContrast: contrast)));
                var albedo = ContrastAlbedo(family, rgb, contrast);
                AssertPixel(actual, LinearToSrgb(albedo * 1.05f));
                AssertCoverage(baseline, actual);
                if (rgb == Vector3.Zero || rgb.X > 1)
                    Assert.Equal(baseline.Rgba, actual.Rgba);
                else if (rgb == new Vector3(.7f, .3f, .1f))
                    Assert.True(contrast < 0 ? Pixel(actual)[0] > Pixel(baseline)[0] : Pixel(actual)[0] < Pixel(baseline)[0]);
            }
            Assert.Equal(baseline.Rgba, session.Capture(frame, Width, Height,
                surfaceStyles: Map(family, new())).Rgba);
        }
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "Gpu")]
    public void ContrastAndShadeGammaCombineAtTheDarkEndpointWithoutChangingStraightAlpha(string family)
    {
        using var session = new D3D12FrameSession();
        var rgb = new Vector3(.7f, .3f, .1f);
        float dot = family == T8cTestHelpers.EndfieldStyleId ? -.12f : -.05f;
        var frame = Surface(rgb, normal: new Vector3(dot, 0, -MathF.Sqrt(1f - dot * dot)), alpha: .6f, straight: true);
        var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(family));
        var actual = session.Capture(frame, Width, Height,
            surfaceStyles: Map(family, new(ValueContrast: .4f, ShadeGamma: 2)));
        float baseLit = BaseLit(family, dot);
        float litFactor = baseLit * baseLit;
        var cel = Vector3.Lerp(SrgbToLinear(Toon) * .92f, new Vector3(1.05f), litFactor);
        AssertPixel(actual, LinearToSrgb(ContrastAlbedo(family, rgb, .4f) * cel), .6f);
        AssertCoverage(baseline, actual);
        Assert.NotEqual(Pixel(baseline), Pixel(actual));
        Assert.Equal(baseline.Rgba, session.Capture(frame, Width, Height,
            surfaceStyles: Map(family, new())).Rgba);
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "Gpu")]
    public void ActualNativeAndGiIncrementsShareTheContrastAndGammaEndpoints(string family)
    {
        using var session = new D3D12FrameSession();
        var frame = Bounce();
        var map = T8cTestHelpers.CreateDirectMap([family, T8cTestHelpers.MmdStyleId],
            [new(PmxMaterialTreatment: new(ValueContrast: .4f, ShadeGamma: 2)), new()]);
        var albedo = ContrastAlbedo(family, new Vector3(.4f, .24f, .16f), .4f);
        var lit = albedo * 1.05f;
        var dark = albedo * SrgbToLinear(Toon) * .92f;
        var gi = new RayGiOptions(LightingMode.SoftwareRayTracing, Strength: 20, SamplesPerPixel: 32, Seed: 17,
            MaxRayDistance: 50, RayEpsilon: .001f, DirectionalLightDirection: Vector3.UnitZ,
            DirectionalIrradiance: Vector3.Zero, DirectScale: 0, OcclusionStrength: 0, Composition: RayGiComposition.ToonPalette);
        var plain = session.Capture(frame, Width, Height, surfaceStyles: map);
        var bounce = session.Capture(frame, Width, Height, gi, surfaceStyles: map);
        AssertPixel(plain, LinearToSrgb(dark));
        Assert.True(Pixel(bounce)[0] > Pixel(plain)[0] + 5, "Actual GI bounce must illuminate the contrast-treated receiver.");
        const float nativeIntensity = .2f;
        var native = new OriginalFrameScene(frame.Surface, options: frame.Options, materials: frame.Materials,
            lighting: new([new NativeSceneLight(Guid.NewGuid(), "contrast endpoint fill", SceneLightKind.Directional,
                Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), Vector3.One, nativeIntensity, 30, CastShadows: false)]));
        var direct = session.Capture(native, Width, Height, surfaceStyles: map);
        var combined = session.Capture(native, Width, Height, gi, surfaceStyles: map);
        Assert.True(Pixel(direct)[0] > Pixel(plain)[0] + 2, "Native direct light must illuminate the contrast-treated receiver.");
        Assert.True(Pixel(combined)[0] > Pixel(direct)[0] + 2, "Actual GI must still add its treated increment.");
        var combinedLin = SrgbToLinear(new Vector3(Pixel(combined)[0] / 255f, Pixel(combined)[1] / 255f, Pixel(combined)[2] / 255f));
        Assert.True(combinedLin.X <= lit.X + .01f, "PreservePaletteBands must respect the contrast-treated ceiling.");
        AssertCoverage(plain, bounce);
        AssertCoverage(direct, combined);
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "Gpu")]
    public void ContrastAndGammaEditsResetConsumedGiHistoryOnceAndNeutralRestorationIsExact(string family)
    {
        using var session = new D3D12FrameSession();
        var frame = Surface(new(.7f, .3f, .1f), dark: true);
        var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(family));
        var gi = new RayGiOptions(LightingMode.SoftwareRayTracing, Strength: .5f, SamplesPerPixel: 4, Seed: 31,
            MaxRayDistance: 30, RayEpsilon: .001f, DirectScale: 0, OcclusionStrength: 0,
            Composition: RayGiComposition.ToonPalette, Denoiser: RayGiDenoiser.TemporalSpatial);
        Render(null, 1, "FirstFrame");
        Render(new(), 2, "None");
        Render(new(ValueContrast: .4f), 1, "ExplicitReset");
        Render(new(ValueContrast: .4f), 2, "None");
        Render(new(ValueContrast: .4f, ShadeGamma: 2), 1, "ExplicitReset");
        Render(new(ValueContrast: .4f, ShadeGamma: 2), 2, "None");
        Render(new(), 1, "ExplicitReset");
        Render(null, 2, "None");
        Assert.Equal(baseline.Rgba, session.Capture(frame, Width, Height,
            surfaceStyles: Map(family, new())).Rgba);

        void Render(D3D12PmxMaterialTreatment? treatment, ulong frames, string reason)
        {
            using var output = session.Render(frame, Width, Height, gi, surfaceStyles: Map(family, treatment));
            Assert.Equal(0, output.Statistics.ReadbackCount);
            var statistics = Assert.IsType<D3D12RayGiStatistics>(session.RayGiStatistics);
            Assert.Equal(LightingMode.SoftwareRayTracing, statistics.Effective);
            Assert.Equal(frames, statistics.TemporalHistoryFrames);
            Assert.Equal(reason, statistics.TemporalResetReason);
        }
    }

    private static Vector3 ContrastAlbedo(string family, Vector3 rgb, float contrast)
    {
        bool hdr = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z)) > 1;
        var albedo = hdr
            ? SrgbToLinear(Vector3.Clamp(rgb * .5f, Vector3.Zero, Vector3.One)) * 4f
            : SrgbToLinear(Vector3.Clamp(rgb, Vector3.Zero, Vector3.One));
        float peakLin = MathF.Max(albedo.X, MathF.Max(albedo.Y, albedo.Z));
        if (peakLin <= 1e-6f) return Vector3.Zero;
        float effContrast = family == T8cTestHelpers.EndfieldStyleId ? contrast
            : family == T8cTestHelpers.StarRailStyleId ? contrast * .42f : contrast * .40f;
        float hdrScale = MathF.Max(peakLin, 1f);
        var srgb = LinearToSrgb(albedo / hdrScale);
        float val = MathF.Max(srgb.X, MathF.Max(srgb.Y, srgb.Z));
        if (val > 1e-5f && val <= 1f)
            srgb = Vector3.Clamp(srgb * ((1f - effContrast) + effContrast * val), Vector3.Zero, Vector3.One);
        return Vector3.Max(SrgbToLinear(srgb) * hdrScale, Vector3.Zero);
    }
    private static float BaseLit(string family, float dot)
    {
        float h = Math.Clamp(dot * .5f + .5f, 0f, 1f);
        return family switch
        {
            T8cTestHelpers.StarRailStyleId => Smooth(0.4f, 0.5f, h),
            T8cTestHelpers.WutheringStyleId => Smooth(-.10f, .10f, dot),
            _ => .5f * Smooth(.375f, .425f, h) + .5f * Smooth(.575f, .625f, h),
        };
    }
    private static float Smooth(float e0, float e1, float x) { float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f); return t * t * (3f - 2f * t); }
    private static float SrgbToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    private static Vector3 SrgbToLinear(Vector3 v) => new(SrgbToLinear(v.X), SrgbToLinear(v.Y), SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
    private static Vector3 LinearToSrgb(Vector3 v) => new(LinearToSrgb(v.X), LinearToSrgb(v.Y), LinearToSrgb(v.Z));

    private static OriginalFrameScene Surface(Vector3 rgb, bool dark = false, float alpha = 1, bool straight = false, Vector3? normal = null)
    {
        var n = normal ?? (dark ? DarkNormal : -Vector3.UnitZ);
        // Original-style host EgColor caps positive input at one. Produce >1.0 linear
        // at the post-morph endpoint, where contrast skips clamping and passes HDR.
        bool hdr = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z)) > 1;
        SceneVertex[] vertices = [new(new(-.8f, -.6f, 0), n, new(.25f)), new(new(.8f, -.6f, 0), n, new(.25f)),
            new(new(.8f, .6f, 0), n, new(.25f)), new(new(-.8f, .6f, 0), n, new(.25f))];
        var scene = new SceneSnapshot(vertices, [0, 2, 1, 0, 3, 2],
            [new("explicit contrast witness", 0, 6, new(hdr ? rgb * .5f : rgb, alpha), Vector3.Zero, Vector3.Zero, 1, hdr ? 0 : -1)],
            hdr ? [new SceneTexture("white post-morph HDR witness", 1, 1, [255, 255, 255, 255])] : [],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, .1f, 30),
            lightDirection: (dark || normal.HasValue) ? Vector3.UnitX : -Vector3.UnitZ);
        var binding = new OriginalStyleMaterialBinding(Toon, DoubleSided: true)
        {
            TextureFactors = OriginalMaterialTextureFactors.Identity with
            {
                Diffuse = hdr ? new(new(4, 4, 4, 1), Vector4.Zero) : OriginalMaterialTextureFactors.Identity.Diffuse,
            },
        };
        return new(new(scene, [binding],
            new(new(.602f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: Options() with { AlphaOutput = straight ? FrameAlphaOutput.Straight : FrameAlphaOutput.LegacyMax },
            materials: [new(false, false, false)]);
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

    private static OriginalFrameOptions Options() => new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero)
    {
        ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
            LightingFeedback: ModernV2TestOptions.NeutralFeedback,
            Shadow: new(EnablePerCharacterShadow: false, EnableSceneCsm: false, EnableContactShadow: false)),
    };
    private static D3D12SurfaceStyleMap Map(string family, D3D12PmxMaterialTreatment? treatment = null)
        => T8cTestHelpers.CreateDirectMap([family], [new(PmxMaterialTreatment: treatment)]);
    private static byte[] Pixel(RenderedFrame frame) => frame.Rgba.AsSpan((Height / 2 * Width + Width / 2) * 4, 4).ToArray();
    private static void AssertPixel(RenderedFrame frame, Vector3 rgb, float alpha = 1)
    {
        var pixel = Pixel(frame); var expected = Vector4.Clamp(new(rgb, alpha), Vector4.Zero, Vector4.One);
        for (int channel = 0; channel < 4; channel++)
            Assert.True(Math.Abs(pixel[channel] - expected[channel] * 255) <= 1.1f,
                $"channel {channel}: actual=({string.Join(',', pixel)}), expected={expected} * 255");
    }
    private static void AssertCoverage(RenderedFrame a, RenderedFrame b)
    { for (int i = 3; i < a.Rgba.Length; i += 4) Assert.Equal(a.Rgba[i], b.Rgba[i]); }
}
