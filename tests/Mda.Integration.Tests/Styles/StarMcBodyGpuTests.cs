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

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class StarMcBodyGpuTests
{
    private const int Size = 97;
    private static readonly Vector3 DefaultShadowColor = new(.62f, .66f, .72f);

    private static StyleMaterialBindingData Body(
        string family,
        float? normalStrength = 1f,
        float? detailStrength = 1f,
        float? metallicSaturation = 1f,
        float? highlightCoefficient = .35f,
        float? highlightStrength = 1f,
        float? rotationRadians = 0f,
        float? shadowCoefficient = .5f,
        float? shadowSoftness = .1f,
        float? shadowColorStrength = 1f,
        float? warmBandStrength = .35f,
        Vector3? shadowColor = null,
        Vector3? rimColor = null,
        float? rimStrength = 0f,
        float? rimSize = .75f,
        float? rimDirectionRadians = 0f)
        => T8cTestHelpers.StarMcBodyBinding(
            family, 0, 1, 2, 3, "LinearRgb",
            normalStrength: normalStrength ?? 1f,
            detailStrength: detailStrength ?? 1f,
            metallicSaturation: metallicSaturation ?? 1f,
            highlightCoefficient: highlightCoefficient ?? .35f,
            highlightStrength: highlightStrength ?? 1f,
            rotationRadians: rotationRadians ?? 0f,
            shadowCoefficient: shadowCoefficient ?? .5f,
            shadowSoftness: shadowSoftness ?? .1f,
            shadowColorStrength: shadowColorStrength ?? 1f,
            warmBandStrength: warmBandStrength ?? .35f,
            shadowColor: shadowColor,
            rimColor: rimColor,
            rimStrength: rimStrength ?? 0f,
            rimSize: rimSize ?? .75f,
            rimDirectionRadians: rimDirectionRadians ?? 0f);

    [Fact, Trait("Category", "Gpu")]
    public void SpatialDetailUsesGreenSoftLightAndPreservesStraightCoverage()
    {
        using var session = new D3D12FrameSession();
        var frame = Frame(detail: new("spatial detail G", 2, 1, [255, 0, 200, 0, 0, 255, 10, 255]));
        var neutralOff = Body(T8cTestHelpers.WutheringStyleId, detailStrength: 0, normalStrength: 0, highlightStrength: 0, shadowColorStrength: 0);
        var neutralOn = Body(T8cTestHelpers.WutheringStyleId, detailStrength: 1, normalStrength: 0, highlightStrength: 0, shadowColorStrength: 0);
        var baseline = session.Capture(frame, Size, Size, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, neutralOff, frame));
        var actual = session.Capture(frame, Size, Size, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, neutralOn, frame));
        foreach (int x in new[] { 36, 60 })
        {
            var snapshot = frame.Surface.Snapshot;
            // Orthographic quad is 1.6 units wide; pixel centers are unprojected
            // independently of shader interpolation or generated tangent buffers.
            Matrix4x4.Invert(snapshot.Camera.ViewProjection(Size, Size), out var inverse);
            var p = Vector4.Transform(new Vector4(2f * (x + .5f) / Size - 1, 0, 0, 1), inverse);
            float u = (p.X / p.W + .8f) / 1.6f;
            float g = MatcapOracle.BilinearRepeat(snapshot.Textures[1].Rgba, 2, 1, new(u, .5f), false).Y;
            int at = (48 * Size + x) * 4;
            for (int ch = 0; ch < 3; ch++)
            {
                float c = SrgbToLinear(baseline.Rgba[at + ch] / 255f) / 1.05f;
                float expected = LinearToSrgb((c + .5f * (2 * g - 1) * c * (1 - c)) * 1.05f);
                Assert.InRange(Math.Abs(actual.Rgba[at + ch] - expected * 255), 0, 1.7f);
            }
        }
        AssertCoverage(baseline, actual);
        var ignored = Frame(detail: new("ignored detail RBA", 2, 1, [0, 0, 0, 255, 255, 255, 255, 0]));
        Assert.Equal(actual.Rgba, session.Capture(ignored, Size, Size,
            surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, neutralOn, ignored)).Rgba);
    }

    [Fact, Trait("Category", "Gpu")]
    public void McPackedRgChangesBodyLightingAndBlueAlphaNeverBecomeNormalZ()
    {
        using var session = new D3D12FrameSession();
        var binding = Body(T8cTestHelpers.WutheringStyleId, highlightStrength: 0, detailStrength: 0,
            shadowCoefficient: .5f, shadowSoftness: .4f, warmBandStrength: 0f);
        // Screen-space cotangent perturbation with N = -Z, dp1 = -X, duv1.x < 0 gives tangent = -X,
        // so packed R < 128 tilts +X (128 is flat N=-Z -> dot=0; 26 tilts strongly toward +X -> dot=+0.8).
        var flat = Frame(normal: new("flat RG", 1, 1, [128, 128, 0, 0]), light: Vector3.UnitX);
        var tilted = Frame(normal: new("tilted RG", 1, 1, [26, 128, 0, 0]), light: Vector3.UnitX);
        float edge = 1 - .5f * (220f / 255);
        float qFlat = .05f + .95f * Math.Clamp((.5f - (edge - .4f)) / .4f, 0, 1);
        float nxTilted = MathF.Max(-(26f / 255f * 2f - 1f), 0f);
        float qTilted = .05f + .95f * Math.Clamp(((nxTilted * .5f + .5f) - (edge - .4f)) / .4f, 0, 1);
        float flatBlend = Math.Clamp(qFlat * 3.333333969116211f - 2.000000476837158f, 0, 1);
        float tiltedBlend = Math.Clamp(qTilted * 3.333333969116211f - 2.000000476837158f, 0, 1);
        Assert.InRange(flatBlend, .78f, .81f);
        Assert.Equal(1f, tiltedBlend);
        var c = SrgbToLinear(new Vector3(.25f, .17f, .10f));
        float value = Math.Clamp(MathF.Max(c.X, MathF.Max(c.Y, c.Z)), 0f, 1f);
        var squared = Vector3.Lerp(c, c * c, Math.Clamp(value + .5f, 0f, 1f));
        float donorValue = MathF.Max(squared.X, MathF.Max(squared.Y, squared.Z));
        var recomposed = Vector3.Lerp(squared, new Vector3(donorValue), value * (1f - value) + .5f);
        var ratio = new Vector3(recomposed.X / c.X, recomposed.Y / c.Y, recomposed.Z / c.Z);
        var shadowRgb = SrgbToLinear(DefaultShadowColor) * Vector3.Lerp(Vector3.One, Vector3.Clamp(ratio, Vector3.Zero, Vector3.One), .35f);
        var first = session.Capture(flat, Size, Size, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, binding, flat));
        var changed = session.Capture(tilted, Size, Size, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, binding, tilted));
        AssertVisibleDifference(first, changed);
        int center = (48 * Size + 48) * 4;
        for (int channel = 0; channel < 3; channel++)
        {
            float shadow = shadowRgb[channel] * .92f / 1.05f;
            float changedLin = SrgbToLinear(changed.Rgba[center + channel] / 255f);
            float expected = LinearToSrgb(changedLin * (shadow + (1 - shadow) * flatBlend)) * 255f;
            Assert.InRange(Math.Abs(first.Rgba[center + channel] - expected), 0, 1.7f);
        }
        var ignored = Frame(normal: new("same RG ignored BA", 1, 1, [26, 128, 255, 255]), light: Vector3.UnitX);
        Assert.Equal(changed.Rgba, session.Capture(ignored, Size, Size, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, binding, ignored)).Rgba);
        AssertCoverage(first, changed);
    }

    [Fact, Trait("Category", "Gpu")]
    public void McWarmBandStrengthAddsDualWarmTerminatorAtBoundary()
    {
        using var session = new D3D12FrameSession();
        var frame = Frame(normal: new("boundary RG", 1, 1, [132, 128, 0, 0]), light: Vector3.UnitX);
        var warmOff = Body(T8cTestHelpers.WutheringStyleId, highlightStrength: 0, detailStrength: 0,
            shadowCoefficient: .5f, shadowSoftness: .4f, warmBandStrength: 0f);
        var warmOn = Body(T8cTestHelpers.WutheringStyleId, highlightStrength: 0, detailStrength: 0,
            shadowCoefficient: .5f, shadowSoftness: .4f, warmBandStrength: 1f);
        var baseline = session.Capture(frame, Size, Size, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, warmOff, frame));
        var warmed = session.Capture(frame, Size, Size, surfaceStyles: Map(T8cTestHelpers.WutheringStyleId, warmOn, frame));
        AssertVisibleDifference(baseline, warmed);
        AssertCoverage(baseline, warmed);
        int center = (48 * Size + 48) * 4;
        // At t ~ 0.88 inside the dual warm band, red relative to blue increases cleanly over warmBandStrength=0.
        Assert.True(warmed.Rgba[center] * baseline.Rgba[center + 2] > baseline.Rgba[center] * warmed.Rgba[center + 2]);
    }

    [Theory, InlineData(T8cTestHelpers.StarRailStyleId), InlineData(T8cTestHelpers.WutheringStyleId)]
    [Trait("Category", "Gpu")]
    public void CameraNormalMatcapAndExplicitMetalSaturationWorkWithZeroPmxSpecular(string family)
    {
        using var session = new D3D12FrameSession();
        var frame = Frame(normalDirection: Vector3.Normalize(new Vector3(.75f, .1f, -1)));
        var off = Body(family, shadowColorStrength: 0, detailStrength: 0, normalStrength: 0, highlightCoefficient: 1, highlightStrength: 0);
        var on = Body(family, shadowColorStrength: 0, detailStrength: 0, normalStrength: 0, highlightCoefficient: 1, highlightStrength: 1);
        var rotatedBinding = Body(family, shadowColorStrength: 0, detailStrength: 0, normalStrength: 0, highlightCoefficient: 1, highlightStrength: 1,
            rotationRadians: 1.7f, metallicSaturation: .2f);
        var baseline = session.Capture(frame, Size, Size, surfaceStyles: Map(family, off, frame));
        var actual = session.Capture(frame, Size, Size, surfaceStyles: Map(family, on, frame));
        var rotated = session.Capture(frame, Size, Size, surfaceStyles: Map(family, rotatedBinding, frame));
        AssertVisibleDifference(baseline, actual);
        AssertVisibleDifference(actual, rotated);
        AssertCoverage(baseline, actual);
        var ignored = Frame(normalDirection: Vector3.Normalize(new Vector3(.75f, .1f, -1)),
            cap: new("same RGB unused alpha", 2, 2, [20, 190, 80, 255, 230, 50, 150, 0, 80, 10, 240, 255, 250, 220, 30, 0]));
        Assert.Equal(actual.Rgba, session.Capture(ignored, Size, Size, surfaceStyles: Map(family, on, ignored)).Rgba);
    }

    [Theory, InlineData(T8cTestHelpers.StarRailStyleId), InlineData(T8cTestHelpers.WutheringStyleId)]
    [Trait("Category", "Gpu")]
    public void DirectionalFresnelRimChangesOnlyCoveredColor(string family)
    {
        using var session = new D3D12FrameSession();
        var frame = Frame(normalDirection: Vector3.Normalize(new Vector3(.995f, 0, -.1f)));
        var off = Body(family, detailStrength: 0, highlightStrength: 0, shadowColorStrength: 0,
            rimStrength: 0, rimSize: .8f, rimDirectionRadians: MathF.PI, rimColor: new(.7f, .3f, .1f));
        var on = Body(family, detailStrength: 0, highlightStrength: 0, shadowColorStrength: 0,
            rimStrength: .8f, rimSize: .8f, rimDirectionRadians: MathF.PI, rimColor: new(.7f, .3f, .1f));
        var turned = Body(family, detailStrength: 0, highlightStrength: 0, shadowColorStrength: 0,
            rimStrength: .8f, rimSize: .8f, rimDirectionRadians: 0f, rimColor: new(.7f, .3f, .1f));
        var baseline = session.Capture(frame, Size, Size, surfaceStyles: Map(family, off, frame));
        var actual = session.Capture(frame, Size, Size, surfaceStyles: Map(family, on, frame));
        var rotated = session.Capture(frame, Size, Size, surfaceStyles: Map(family, turned, frame));
        AssertVisibleDifference(baseline, actual);
        AssertVisibleDifference(actual, rotated);
        AssertCoverage(baseline, actual);
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    [Trait("Category", "Gpu")]
    public void ActualNativeGiPipelinesBindBodyResourcesAndRemoveCleanly(bool native, bool gi)
    {
        using var session = new D3D12FrameSession();
        var frame = Frame(native: native, light: Vector3.Normalize(new Vector3(.6f, 0, -.8f)));
        var options = gi ? new RayGiOptions(LightingMode.SoftwareRayTracing, SamplesPerPixel: 2,
            Seed: 47, Composition: RayGiComposition.ToonPalette) : null;
        foreach (var family in new[] { T8cTestHelpers.StarRailStyleId, T8cTestHelpers.WutheringStyleId })
        {
            var binding = Body(family);
            var baseline = session.Capture(frame, Size, Size, options, surfaceStyles: Map(family, null, frame));
            var actual = session.Capture(frame, Size, Size, options, surfaceStyles: Map(family, binding, frame));
            AssertVisibleDifference(baseline, actual);
            AssertCoverage(baseline, actual);
            Assert.Equal(baseline.Rgba, session.Capture(frame, Size, Size, options, surfaceStyles: Map(family, null, frame)).Rgba);
        }
    }

    private static D3D12SurfaceStyleMap Map(string family, StyleMaterialBindingData? binding, OriginalFrameScene frame)
        => T8cTestHelpers.CreateSingleBindingMap(family, binding, D3D12CharacterMaterialRole.Body, frame: frame);
    private static OriginalFrameScene Frame(SceneTexture? normal = null, SceneTexture? detail = null, SceneTexture? cap = null,
        Vector3? normalDirection = null, Vector3? light = null, bool native = false)
    {
        var n = normalDirection ?? -Vector3.UnitZ;
        SceneVertex[] vertices = [new(new(-.8f,-.8f,0),n,new(0,0)),new(new(.8f,-.8f,0),n,new(1,0)),
            new(new(.8f,.8f,0),n,new(1,1)),new(new(-.8f,.8f,0),n,new(0,1))];
        var material = new SceneMaterial("explicit body",0,6,new(.25f,.17f,.10f,.61f),Vector3.Zero,Vector3.Zero,4);
        SceneTexture[] textures = [normal ?? new("normal RG",1,1,[128,128,255,0]),
            detail ?? new("detail G",1,1,[0,128,0,0]),new("mask RB",1,1,[220,37,190,0]),
            cap ?? new("camera normal cap",2,2,[20,190,80,0,230,50,150,255,80,10,240,0,250,220,30,255])];
        var scene = new SceneSnapshot(vertices,[0,2,1,0,3,2],[material],textures,
            camera:new(new(0,0,-5),Vector3.Zero,Vector3.UnitY,2.6f,.1f,30),lightDirection:light ?? -Vector3.UnitZ);
        return new(new(scene,[new(new(.2f),DoubleSided:true)],new(new(.602f),Vector3.One,Matrix4x4.Identity,OriginalTextureSampling.PointClamp)),
            options:new(OriginalAlphaBlendMode.Normal,true,false,BackgroundColor:Vector4.Zero,AlphaOutput:FrameAlphaOutput.Straight)
            {
                ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: ModernV2TestOptions.NeutralFeedback,
                    Shadow: new(EnablePerCharacterShadow: false, EnableSceneCsm: false, EnableContactShadow: false)),
            },
            lighting:native?new([new NativeSceneLight(Guid.NewGuid(),"fill",SceneLightKind.Directional,Vector3.Zero,
                Quaternion.Identity,new(.3f,.4f,.5f),.2f,30,CastShadows:false)]):null);
    }
    private static float SrgbToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    private static Vector3 SrgbToLinear(Vector3 v) => new(SrgbToLinear(v.X), SrgbToLinear(v.Y), SrgbToLinear(v.Z));
    private static float LinearToSrgb(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
    private static void AssertVisibleDifference(RenderedFrame a, RenderedFrame b)
    {
        int changed = 0;
        for (int i=0;i<a.Rgba.Length;i+=4)
            if (!a.Rgba.AsSpan(i,3).SequenceEqual(b.Rgba.AsSpan(i,3))) changed++;
        Assert.True(changed > 100, $"Only {changed} covered pixels changed.");
    }
    private static void AssertCoverage(RenderedFrame a, RenderedFrame b)
    {
        for(int i=0;i<a.Rgba.Length;i+=4)
        {
            Assert.Equal(a.Rgba[i+3],b.Rgba[i+3]);
            if(b.Rgba[i+3]==0) Assert.Equal(new byte[4],b.Rgba.AsSpan(i,4).ToArray());
        }
    }
}
