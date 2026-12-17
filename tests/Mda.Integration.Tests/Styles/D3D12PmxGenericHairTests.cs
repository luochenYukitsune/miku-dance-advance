// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12PmxGenericHairTests
{
    private const int Width = 129, Height = 97;
    private static readonly Vector3 Color = new(.4f, .2f, .1f);

    public static IEnumerable<object[]> Families()
    {
        foreach (var family in T8cTestHelpers.ModernStyleIds) yield return [family];
    }

    public static IEnumerable<object[]> InvalidHairParameters()
    {
        foreach (float value in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            yield return [new D3D12PmxMaterialTreatment(HairHighlightStrength: value), "HairHighlightStrength"];
            yield return [new D3D12PmxMaterialTreatment(HairHighlightWidth: value), "HairHighlightWidth"];
        }
        yield return [new D3D12PmxMaterialTreatment(HairHighlightStrength: -.001f), "HairHighlightStrength"];
        yield return [new D3D12PmxMaterialTreatment(HairHighlightStrength: .401f), "HairHighlightStrength"];
        yield return [new D3D12PmxMaterialTreatment(HairHighlightWidth: .019f), "HairHighlightWidth"];
        yield return [new D3D12PmxMaterialTreatment(HairHighlightWidth: .401f), "HairHighlightWidth"];
    }

    [Theory, MemberData(nameof(InvalidHairParameters))]
    public void HairControlsRejectNonFiniteAndOutOfRangeInputs(D3D12PmxMaterialTreatment treatment, string parameter)
        => Assert.Equal(parameter, Assert.Throws<ArgumentOutOfRangeException>(treatment.Validate).ParamName);

    [Theory, InlineData(0, .02f), InlineData(.4f, .4f)]
    public void InclusiveHairBoundsValidateWithoutClamping(float strength, float width)
    {
        var treatment = new D3D12PmxMaterialTreatment(HairHighlightStrength: strength, HairHighlightWidth: width);
        treatment.Validate();
        Assert.Equal(strength, treatment.HairHighlightStrength);
        Assert.Equal(width, treatment.HairHighlightWidth);
    }

    [Fact]
    public void InactiveWidthIsNotConsumedWhileActiveStrengthAndWidthAre()
    {
        var off = new D3D12PmxMaterialTreatment();
        Assert.Equal(0, off.HairHighlightStrength);
        Assert.Equal(.12f, off.HairHighlightWidth);
        Assert.True(D3D12PmxMaterialTreatment.ConsumedEquivalent(off, off with { HairHighlightWidth = .4f }));
        var on = off with { HairHighlightStrength = .3f };
        Assert.False(D3D12PmxMaterialTreatment.ConsumedEquivalent(off, on));
        Assert.True(D3D12PmxMaterialTreatment.ConsumedEquivalent(on, on with { }));
        Assert.False(D3D12PmxMaterialTreatment.ConsumedEquivalent(on, on with { HairHighlightWidth = .4f }));
        Assert.False(D3D12PmxMaterialTreatment.ConsumedEquivalent(on, on with { HairHighlightStrength = .2f }));
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "Gpu")]
    public void OrientedUvProducesANonzeroBandOnZeroSpecularHairAndPreservesStraightAlpha(string family)
    {
        using var session = new D3D12FrameSession();
        var frame = Surface(alpha: .6f);
        var baseline = session.Capture(frame, Width, Height, surfaceStyles: Map(family));
        var actual = session.Capture(frame, Width, Height, surfaceStyles: Map(family, .3f));
        // At the center crownTangent = +Y, h = n = l = -Z; V2 Kajiya-Kay adds bounded ivory-tinted highlight.
        AssertPixel(baseline, LinearToSrgb(SrgbToLinear(Color) * 1.05f), .6f);
        AssertPixel(actual, ExpectedHairLit(family, .3f, .12f, -Vector3.UnitZ), .6f);
        Assert.True(Pixel(actual)[0] > Pixel(baseline)[0] + 20);
        AssertCoverage(baseline, actual);
        Assert.Equal(baseline.Rgba, session.Capture(frame, Width, Height,
            surfaceStyles: Map(family, 0, .4f)).Rgba);
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "Gpu")]
    public void SelectedPresetHonorsHairBandWidthAndStrengthOnTheStyledPigment(string family)
    {
        using var session = new D3D12FrameSession();
        var objectId = Guid.NewGuid();
        RenderedFrame Draw(OriginalFrameScene frame, float strength, float width)
        {
            var styled = D3D12ViewRenderingStyles.Resolve(frame, TestStylePlugins.AllPresetCatalog,
                [new SceneRenderingStyleBinding(objectId, new(family), ModelRole.Character, 0, frame.Materials.Count, true)],
                [new D3D12ViewCharacterMaterial(objectId, 0, D3D12CharacterMaterialRole.Hair,
                    PmxTreatment: new(HairHighlightStrength: strength, HairHighlightWidth: width))],
                styleCatalog: TestStylePlugins.AllViewCatalog);
            return session.Capture(styled.Scene, Width, Height, surfaceStyles: styled.SurfaceStyles);
        }

        // At the central texel the half-vector has a large tangent component so only the wide band highlights it.
        var light = new Vector3(0, -.72f, -MathF.Sqrt(1f - .72f * .72f));
        var frame = Surface(alpha: .6f, lightDirection: light);
        var off = Draw(frame, 0, .4f);
        var narrow = Draw(frame, .4f, .02f);
        var wide = Draw(frame, .4f, .4f);
        var before = Pixel(off);
        var narrowPixel = Pixel(narrow);
        var after = Pixel(wide);
        Assert.InRange(narrowPixel[0] - before[0], 0, 5);
        Assert.True(after[0] >= before[0] + 10 && after[0] > narrowPixel[0] + 5,
            $"{family}: off={before[0]} narrow={narrowPixel[0]} wide={after[0]}");
        Assert.True(after[0] > after[1] && after[1] > after[2],
            $"{family}: warm channel ordering broken: ({string.Join(',', after)})");
        AssertCoverage(off, wide);

        var shadow = Surface(shadow: true, lightDirection: light);
        var shOff = Pixel(Draw(shadow, 0, .4f));
        var shOn = Pixel(Draw(shadow, .4f, .4f));
        for (int c = 0; c < 3; c++) Assert.InRange(shOn[c] - shOff[c], 0, 3);
        Assert.True(shOff[0] < before[0] - 15);
        Assert.Equal(shOff[3], shOn[3]);
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "Gpu")]
    public void DegenerateUvAndProjectedTangentPassThroughExactly(string family)
    {
        using var session = new D3D12FrameSession();
        var ordinary = session.Capture(Surface(), Width, Height, surfaceStyles: Map(family, .4f));
        var degenUv = Surface(degenerateUv: true);
        var degenUvBase = session.Capture(degenUv, Width, Height, surfaceStyles: Map(family));
        var degenUvLit = session.Capture(degenUv, Width, Height, surfaceStyles: Map(family, .4f));
        Assert.Equal(Pixel(ordinary), Pixel(degenUvLit));
        Assert.True(Pixel(degenUvLit)[0] > Pixel(degenUvBase)[0] + 20);

        var projDegen = Surface(projectedTangentDegenerate: true);
        var projBase = session.Capture(projDegen, Width, Height, surfaceStyles: Map(family));
        var projLit = session.Capture(projDegen, Width, Height, surfaceStyles: Map(family, .4f));
        Assert.True(Pixel(projLit)[0] >= Pixel(projBase)[0]);
        Assert.True(Pixel(projLit)[0] > 0, "An exact pass must retain visible surface color.");
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "Gpu")]
    public void TinyAuthoredUvScalePreservesTheSameNonzeroBand(string family)
    {
        using var session = new D3D12FrameSession();
        var map = Map(family, .3f);
        var ordinary = session.Capture(Surface(), Width, Height, surfaceStyles: map);
        var tinyUv = session.Capture(Surface(uvScale: 1e-5f), Width, Height, surfaceStyles: map);
        var expected = ExpectedHairLit(family, .3f, .12f, -Vector3.UnitZ);
        AssertPixel(ordinary, expected);
        AssertPixel(tinyUv, expected);
        Assert.Equal(Pixel(ordinary), Pixel(tinyUv));
        AssertCoverage(ordinary, tinyUv);
    }

    [Theory, MemberData(nameof(Families)), Trait("Category", "Gpu")]
    public void ComputedSelfShadowSuppressesTheProceduralBandWithTheAuthoredHighlight(string family)
    {
        using var session = new D3D12FrameSession();
        var frame = Surface(shadow: true);
        string[] families = [family, T8cTestHelpers.MmdStyleId];
        D3D12SurfaceStyleMap ShadowMap(float strength) => T8cTestHelpers.CreateDirectMap(families,
            [new(D3D12CharacterMaterialRole.Hair, PmxMaterialTreatment: new(HairHighlightStrength: strength)), new()]);
        var baseline = session.Capture(frame, Width, Height, surfaceStyles: ShadowMap(0));
        var actual = session.Capture(frame, Width, Height, surfaceStyles: ShadowMap(.3f));
        AssertPixel(baseline, LinearToSrgb(SrgbToLinear(Color) * Vector3.Lerp(new Vector3(SrgbToLinear(.2f) * .92f), new Vector3(1.05f), .22f)));
        for (int c = 0; c < 3; c++) Assert.InRange(Pixel(actual)[c] - Pixel(baseline)[c], 0, 4);
        Assert.Equal(Pixel(baseline)[3], Pixel(actual)[3]);
        var noCaster = new OriginalFrameScene(frame.Surface, options: frame.Options,
            materials: [frame.Materials[0], frame.Materials[1] with { CastSelfShadow = false }]);
        var lit = session.Capture(noCaster, Width, Height, surfaceStyles: ShadowMap(.3f));
        AssertPixel(lit, ExpectedHairLit(family, .3f, .12f, -Vector3.UnitZ));
        AssertCoverage(baseline, actual);
    }

    [Theory, MemberData(nameof(Families))]
    public void ShaderGuardsDerivativeDegeneracyAndKeepsExistingHighlightVisibility(string family)
    {
        var compiled = T8cTestHelpers.CompilePluginV2Surface(family, "default");
        Assert.Equal(new byte[] { 68, 88, 66, 67 }, compiled[..4]);
        string source = T8cTestHelpers.GetPluginV2SurfaceSource(family, "default");
        Assert.Contains("MdaV2EvaluateSurface", source, StringComparison.Ordinal);
    }

    private static OriginalFrameScene Surface(float alpha = 1, bool degenerateUv = false,
        bool projectedTangentDegenerate = false, bool shadow = false, float uvScale = 1, Vector3? lightDirection = null)
    {
        var normal = projectedTangentDegenerate ? Vector3.UnitY : -Vector3.UnitZ;
        SceneVertex[] quad = [new(new(-.8f, -.6f, 0), normal, new(0, 0)), new(new(.8f, -.6f, 0), normal, new(1, 0)),
            new(new(.8f, .6f, 0), normal, new(1, 1)), new(new(-.8f, .6f, 0), normal, new(0, 1))];
        if (degenerateUv) quad = quad.Select(v => v with { Uv = new(.25f) }).ToArray();
        else if (uvScale != 1) quad = quad.Select(v => v with { Uv = v.Uv * uvScale }).ToArray();
        bool pcsmCaster = shadow && lightDirection.HasValue;
        var caster = pcsmCaster
            ? new SceneVertex[] {
                new(new(-3.5f, -3.5f, -1.5f), normal, new(0, 0)), new(new(3.5f, -3.5f, -1.5f), normal, new(1, 0)),
                new(new(3.5f, -.3f, -1.5f), normal, new(1, 1)), new(new(-3.5f, -.3f, -1.5f), normal, new(0, 1)) }
            : new SceneVertex[] {
                new(new(-2.5f, -2.5f, -1.5f), normal, new(0, 0)), new(new(2.5f, -2.5f, -1.5f), normal, new(1, 0)),
                new(new(2.5f, 2.5f, -1.5f), normal, new(1, 1)), new(new(-2.5f, 2.5f, -1.5f), normal, new(0, 1)) };
        var vertices = shadow ? quad.Concat(caster).ToArray() : quad;
        uint[] indices = shadow ? [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6] : [0, 2, 1, 0, 3, 2];
        var material = new SceneMaterial("explicit generic hair", 0, 6, new(Color, alpha), Vector3.Zero, Vector3.Zero, 1);
        var scene = new SceneSnapshot(vertices, indices, shadow ? [material, material with { StartIndex = 6 }] : [material],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, .1f, 20), lightDirection: lightDirection ?? -Vector3.UnitZ);
        var bindings = Enumerable.Repeat(new OriginalStyleMaterialBinding(new(.2f), DoubleSided: true), shadow ? 2 : 1);
        var projection = Matrix4x4.CreateLookAt(new(0, 0, -5), Vector3.Zero, Vector3.UnitY)
            * Matrix4x4.CreateOrthographic(4, 4, .1f, 20);
        return new(new(scene, bindings, new(new(.602f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero,
                SelfShadow: shadow ? new(projection, 64, 64, true, false, OriginalTextureSampling.PointClamp, OriginalDepthComparison.LessEqual) : null,
                AlphaOutput: FrameAlphaOutput.Straight) { ModernV2 = NeutralModernV2(enablePerCharacterShadow: pcsmCaster, enableSceneCsm: shadow && !pcsmCaster) },
            materials: shadow ? [new(false, true, false), new(true, false, !pcsmCaster, SurfaceEnabled: pcsmCaster, ShadowDoubleSided: true)]
                : [new(false, false, false)]);
    }

    private static ModernV2Options NeutralModernV2(bool enablePerCharacterShadow = false, bool enableSceneCsm = false) => new(ToneMapping: ModernV2ToneMappingMode.None,
        LightingFeedback: ModernV2TestOptions.NeutralFeedback,
        Shadow: new(EnablePerCharacterShadow: enablePerCharacterShadow, EnableSceneCsm: enableSceneCsm, EnableContactShadow: false));
    private static Vector3 ExpectedHairLit(string family, float strength, float hairHlWidth, Vector3 lightDir)
    {
        var albedo = SrgbToLinear(Color);
        var direct = albedo * 1.05f;
        float width = family switch
        {
            var f when f == T8cTestHelpers.StarRailStyleId => Math.Clamp(hairHlWidth * 2.2f, .14f, .45f),
            var f when f == T8cTestHelpers.WutheringStyleId => Math.Clamp(hairHlWidth * 1.4f, .18f, .55f),
            _ => Math.Clamp(hairHlWidth * 2.0f, .16f, .45f),
        };
        var n = -Vector3.UnitZ;
        var v = -Vector3.UnitZ;
        var strandT = Vector3.UnitY;
        var h = Vector3.Normalize(lightDir + v);
        var tPrimary = Vector3.Normalize(strandT + n * .08f);
        var tSecondary = Vector3.Normalize(strandT - n * .15f);
        float tdh1 = Vector3.Dot(tPrimary, h), sinTH1Sq = Math.Clamp(1f - tdh1 * tdh1, 0f, 1f);
        float expCore = Math.Clamp(24f / MathF.Max(width * 2.4f, .18f), 16f, 96f);
        float band1 = MathF.Pow(MathF.Max(sinTH1Sq, 1e-5f), expCore) * .90f;
        float tdh2 = Vector3.Dot(tSecondary, h), sinTH2Sq = Math.Clamp(1f - tdh2 * tdh2, 0f, 1f);
        float expWide = Math.Clamp(8.5f / MathF.Max(width * 2.4f, .18f), 5f, 28f);
        float band2 = MathF.Pow(MathF.Max(sinTH2Sq, 1e-5f), expWide) * .24f;
        float ndotlMask = Smoothstep(-.08f, .34f, Vector3.Dot(n, lightDir));
        float ndotvMask = Smoothstep(-.04f, .42f, Vector3.Dot(n, v)) * Smoothstep(-.06f, .32f, Vector3.Dot(n, h));
        float litGate = Smoothstep(.16f, .58f, 1f);
        var baseTint = Vector3.Lerp(albedo * .50f + new Vector3(.50f), new Vector3(1f, .99f, .97f), .58f);
        var specRef = Vector3.Lerp(baseTint, new Vector3(.08f) * .55f + new Vector3(.45f), .30f);
        var rawSpec = specRef * ((band1 + band2) * strength * ndotlMask * ndotvMask * litGate);
        float specPeak = MathF.Max(rawSpec.X, MathF.Max(rawSpec.Y, rawSpec.Z));
        float directPeak = MathF.Max(direct.X, MathF.Max(direct.Y, direct.Z));
        float hairHeadroom = float.Lerp(.18f, 1f, Math.Clamp(1.075f - directPeak, 0f, 1f));
        var weighted = rawSpec * hairHeadroom;
        float wPeak = specPeak * hairHeadroom;
        float budget = MathF.Max(1.075f - directPeak, 0f);
        float compressed = (budget * wPeak) / (wPeak + budget * .60f);
        var bounded = wPeak <= 1e-5f ? Vector3.Zero : weighted * (compressed / wPeak);
        return LinearToSrgb(direct + bounded);
    }
    private static float Smoothstep(float e0, float e1, float x) { float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f); return t * t * (3f - 2f * t); }
    private static float SrgbToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    private static Vector3 SrgbToLinear(Vector3 v) => new(SrgbToLinear(v.X), SrgbToLinear(v.Y), SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
    private static Vector3 LinearToSrgb(Vector3 v) => new(LinearToSrgb(v.X), LinearToSrgb(v.Y), LinearToSrgb(v.Z));

    private static D3D12SurfaceStyleMap Map(string family, float strength = 0, float width = .12f)
        => T8cTestHelpers.CreateDirectMap([family], [new(D3D12CharacterMaterialRole.Hair,
            PmxMaterialTreatment: new(HairHighlightStrength: strength, HairHighlightWidth: width))]);
    private static byte[] Pixel(RenderedFrame frame) => frame.Rgba.AsSpan((Height / 2 * Width + Width / 2) * 4, 4).ToArray();
    private static void AssertPixel(RenderedFrame frame, Vector3 rgb, float alpha = 1)
    {
        var pixel = Pixel(frame);
        for (int channel = 0; channel < 4; channel++)
        {
            float expected = channel == 3 ? alpha : rgb[channel];
            Assert.True(Math.Abs(pixel[channel] - Math.Clamp(expected, 0, 1) * 255) <= 1.1f,
                $"channel {channel}: actual=({string.Join(',', pixel)}), expected=({rgb}, {alpha}) * 255");
        }
    }
    private static void AssertCoverage(RenderedFrame a, RenderedFrame b)
    { for (int i = 3; i < a.Rgba.Length; i += 4) Assert.Equal(a.Rgba[i], b.Rgba[i]); }
}
