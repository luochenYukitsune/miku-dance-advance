// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
[Trait("Category", "Gpu")]
public sealed class CharacterDirectLightPaletteGpuTests
{
    private const int Width = 129, Height = 97;
    private static readonly Vector3 Diffuse = new(.4f, .24f, .16f);
    private static readonly Vector3 Endpoint = Diffuse * .5f;
    private static readonly Vector3 Toon = new(.2f, .3f, .4f);

    [Fact]
    public void StrongWhitePointLightStopsBeforeDiffuseClippingAndAlreadyLitColorStaysExact()
    {
        using var session = new D3D12FrameSession();
        var point = new NativeSceneLight(Guid.NewGuid(), "white point", SceneLightKind.Point, new(0, 0, -2),
            Quaternion.Identity, Vector3.One, 765, 180, CastShadows: false);
        var source = Surface(neutralFeedback: true);
        var legacy = session.Capture(With(source, false, point), Width, Height);
        var selected = session.Capture(With(source, true, point), Width, Height);
        // The ordinary path no longer hard-clips to white: its highlight shoulder keeps
        // the light's hue and leaves headroom, so a shadow cast here would stay visible.
        var legacyPixel = Pixel(legacy);
        var selectedPixel = Pixel(selected);
        Assert.Equal(255, legacyPixel[3]);
        Assert.True(legacyPixel[1] < 255 && legacyPixel[2] < 255, string.Join(",", legacyPixel));
        Assert.True(legacyPixel[0] >= legacyPixel[1] && legacyPixel[1] >= legacyPixel[2], string.Join(",", legacyPixel));
        // Ordinary MMD native light has no preliminary remaining-palette factor.
        // One shared scale preserves its hue rather than filling channels separately, bounded by the lit endpoint.
        var litSource = Surface(primary: -Vector3.UnitZ, neutralFeedback: true);
        var off = session.Capture(With(litSource, true), Width, Height);
        var offPixel = Pixel(off);
        Assert.True(offPixel[0] > offPixel[1] && offPixel[1] > offPixel[2] && offPixel[2] > 0, string.Join(",", offPixel));
        Assert.True(selectedPixel[0] > selectedPixel[1] && selectedPixel[1] > selectedPixel[2], string.Join(",", selectedPixel));
        for (int ch = 0; ch < 3; ch++)
            Assert.True(selectedPixel[ch] <= offPixel[ch] + 1, $"ch={ch} selected={selectedPixel[ch]} endpoint={offPixel[ch]}");
        Assert.InRange(Math.Abs(selectedPixel[2] - offPixel[2]), 0, 2);
        Assert.True(selectedPixel[0] < offPixel[0], $"Expected shared scale to preserve warm headroom on R: selected={selectedPixel[0]}, endpoint={offPixel[0]}");
        var albedo = DecodeSrgb(Diffuse);
        var endpoint = albedo * (1.05f * PrimaryUnit);
        var shadow = CharacterCel(albedo, 0f);
        float distanceFalloff = 1f - 4f / (180f * 180f);
        var pointFill = albedo * (765f * distanceFalloff * distanceFalloff);
        AssertRgb(offPixel, endpoint);
        AssertRgb(selectedPixel, shadow + ShareRemainingPalette(pointFill, endpoint - shadow));
        float excess = pointFill.X - .60f;
        float highlight = .60f + 1.40f * excess / (1.40f + excess);
        AssertRgb(legacyPixel, shadow + (pointFill / pointFill.X) * highlight);
        AssertCoverage(legacy, selected);
        Assert.Equal(off.Rgba, session.Capture(With(litSource, true, point), Width, Height).Rgba);
        Assert.Equal(legacy.Rgba, session.Capture(With(source, false, point), Width, Height).Rgba);
        Assert.Empty(session.LastDebugMessages);
        D3D12OriginalFrameTests.Save("palette-default-legacy", legacy);
        D3D12OriginalFrameTests.Save("palette-default-selected", selected);
        D3D12OriginalFrameTests.Save("palette-default-endpoint", off);
    }

    [Fact]
    public void LowColoredLightKeepsLegacyBytesAndEveryInactiveLightRouteKeepsTheOriginalProgram()
    {
        using var session = new D3D12FrameSession();
        var source = Surface();
        var light = Directional(.02f, new(1, .5f, .25f));
        var legacy = session.Capture(With(source, false, light), Width, Height);
        Assert.Equal(legacy.Rgba, session.Capture(With(source, true, light), Width, Height).Rgba);
        var baseline = session.Capture(With(source, false), Width, Height);
        foreach (var lights in new[] { Array.Empty<NativeSceneLight>(), [light with { Enabled = false }],
            [light with { Intensity = 0 }], [light with { Color = Vector3.Zero }] })
        {
            Assert.Equal(baseline.Rgba, session.Capture(With(source, true, lights), Width, Height).Rgba);
            Assert.Null(session.NativeLightStatistics);
        }
        Assert.Equal(legacy.Rgba, session.Capture(With(source, true, light), Width, Height).Rgba);
    }

    [Fact]
    public void DiffuseCapKeepsAddSphereAuthoredHighlightAndRawAlphaOutsideItsBudget()
    {
        using var session = new D3D12FrameSession();
        var normal = new Vector3(.2f, 0, -MathF.Sqrt(.96f));
        var plain = Surface(normal: normal, alpha: .65f, neutralFeedback: true);
        var decorated = Surface(normal: normal, alpha: .65f, decorated: true, neutralFeedback: true);
        var light = Directional(16);
        var off = session.Capture(With(decorated, true), Width, Height);
        var lit = session.Capture(With(decorated, true, light), Width, Height);
        var plainLit = session.Capture(With(plain, true, light), Width, Height);
        var endpoint = session.Capture(With(Surface(primary: -Vector3.UnitZ, alpha: .65f, neutralFeedback: true), true), Width, Height);
        var litPx = Pixel(lit);
        var plainPx = Pixel(plainLit);
        var endpointPx = Pixel(endpoint);
        var albedo = DecodeSrgb(Diffuse);
        Vector3 fullLight = albedo * (1.05f * PrimaryUnit);
        Vector3 baseCel = CharacterCel(albedo, normal.X);
        Vector3 fill = ShareRemainingPalette(albedo * 16f, fullLight - baseCel);
        float litFactor = Smooth(-.04f, .58f, normal.X);
        float noH = Vector3.Dot(normal, Vector3.Normalize(Vector3.UnitX - Vector3.UnitZ));
        Vector3 specular = DecodeSrgb(new(.08f, .04f, .02f)) * (PrimaryUnit * noH * litFactor);
        Vector3 sph = DecodeSrgb(new Vector3(96, 64, 32) / 255f);
        float luma = Vector3.Dot(sph, new(.2126f, .7152f, .0722f));
        // The small NoH and near head-on view make the metal rim and hard sphere core negligible.
        Assert.True(MathF.Pow(noH, 28f) < .28f);
        float sphereGain = float.Lerp(.45f, 1.10f, Smooth(.06f, .35f, luma)) * .45f;
        Vector3 sphere = sph * (PrimaryUnit * sphereGain * Smooth(.005f, .04f, luma) * Smooth(.14f, .62f, litFactor));
        AssertRgb(endpointPx, fullLight * .65f);
        AssertRgb(plainPx, (baseCel + fill) * .65f);
        AssertRgb(litPx, (baseCel + fill + specular + sphere) * .65f);
        Assert.InRange(Math.Abs(litPx[3] - .65f * 255f), 0f, 1.1f);
        for (int ch = 0; ch < 3; ch++)
            Assert.True(plainPx[ch] <= endpointPx[ch] + 1, $"Diffuse cap exceeded endpoint on ch={ch}: plain={plainPx[ch]}, endpoint={endpointPx[ch]}");
        Assert.True(litPx[0] > plainPx[0] && litPx[1] > plainPx[1] && litPx[2] >= plainPx[2],
            $"Expected authored specular + add-sphere to brighten outside diffuse cap: lit=({string.Join(",", litPx)}), plain=({string.Join(",", plainPx)})");
        Assert.True(litPx[0] - plainPx[0] > litPx[2] - plainPx[2], $"Expected warm decoration delta (R > B), got lit=({string.Join(",", litPx)}), plain=({string.Join(",", plainPx)})");
        AssertCoverage(off, lit);
        AssertCoverage(plainLit, lit);
        Assert.Empty(session.LastDebugMessages);
        D3D12OriginalFrameTests.Save("palette-decorated-off", off);
        D3D12OriginalFrameTests.Save("palette-decorated-lit", lit);
        D3D12OriginalFrameTests.Save("palette-plain-lit", plainLit);
    }

    [Fact]
    public void PreviouslyAcceptedSignedAndOverflowingDomainsKeepLegacyArithmeticWithoutNewRejection()
    {
        using var session = new D3D12FrameSession();
        var source = Surface();
        var mesh = source.Surface.Snapshot;
        var outsideToon = new OriginalFrameScene(new(mesh, [new(new(1.2f, .3f, .4f))], source.Surface.Profile), options: source.Options);
        var signedMesh = new SceneSnapshot(mesh.Vertices, mesh.Indices,
            [mesh.Materials[0] with { DiffuseTexture = 0 }], [new("signed morph", 1, 1, [255, 255, 255, 255])],
            camera: mesh.Camera, lightDirection: mesh.LightDirection);
        var signedBinding = source.Surface.Materials[0] with
        { TextureFactors = OriginalMaterialTextureFactors.Identity with { Diffuse = new(new(-.2f, 1, 1, 1), Vector4.Zero) } };
        var signed = new OriginalFrameScene(new(signedMesh, [signedBinding], source.Surface.Profile), options: source.Options);
        foreach (var frame in new[] { outsideToon, signed })
        {
            var light = Directional(.2f);
            Assert.Equal(session.Capture(With(frame, false, light), Width, Height).Rgba,
                session.Capture(With(frame, true, light), Width, Height).Rgba);
        }
        var overflowing = Directional(float.MaxValue, new(4));
        Assert.Equal(session.Capture(With(source, false, overflowing), Width, Height).Rgba,
            session.Capture(With(source, true, overflowing), Width, Height).Rgba);
    }

    [Fact]
    public void ActualToonPaletteBounceAndDirectLightSpendOneBudgetAndPolicyChangesResetGiHistory()
    {
        using var session = new D3D12FrameSession();
        var original = D3D12RayGiTests.Bounce(); var mesh = original.Surface.Snapshot;
        var vertices = mesh.Vertices.ToArray();
        for (int i = 0; i < 4; i++) vertices[i] = vertices[i] with { Normal = new(-.6f, 0, -.8f) };
        var materials = mesh.Materials.ToArray();
        materials[0] = materials[0] with { Diffuse = new(Diffuse, 1), Ambient = Vector3.Zero, Specular = Vector3.Zero };
        materials[1] = materials[1] with { Emission = new(10) };
        var snapshot = new SceneSnapshot(vertices, mesh.Indices, materials, camera: mesh.Camera, lightDirection: Vector3.UnitX);
        var source = new OriginalFrameScene(new(snapshot, [new(new(.2f)), original.Surface.Materials[1]],
            new(new(.5f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)), options: sourceOptions());
        var litSnapshot = new SceneSnapshot(vertices, mesh.Indices, materials, camera: mesh.Camera, lightDirection: -Vector3.UnitZ);
        var litSource = new OriginalFrameScene(new(litSnapshot, source.Surface.Materials, source.Surface.Profile), options: sourceOptions());
        var gi = new RayGiOptions(LightingMode.SoftwareRayTracing, Strength: 20, SamplesPerPixel: 32, Seed: 17,
            MaxRayDistance: 50, RayEpsilon: .001f, DirectionalIrradiance: Vector3.Zero, DirectScale: 0,
            OcclusionStrength: 0, Composition: RayGiComposition.ToonPalette) { ToonResponse = RayGiToonResponse.PreservePaletteBands };
        var off = session.Capture(With(source, true), Width, Height);
        var bounce = session.Capture(With(source, true), Width, Height, gi);
        var endpoint = session.Capture(With(litSource, true), Width, Height);
        var native = With(source, true, Directional(.67f));
        var nativeDirect = session.Capture(native, Width, Height);
        var nativeGi = session.Capture(native, Width, Height, gi);
        var offPx = Pixel(off);
        var bouncePx = Pixel(bounce);
        var endpointPx = Pixel(endpoint);
        var nativePx = Pixel(nativeDirect);
        var combinedPx = Pixel(nativeGi);
        var albedo = DecodeSrgb(Diffuse);
        var fullLight = albedo * (1.05f * PrimaryUnit);
        var shadow = albedo * DecodeSrgb(new(.2f)) * (.92f * PrimaryUnit);
        // The bright emitter saturates the top of the four GI bands (quarter headroom).
        var bounced = shadow + (fullLight - shadow) * .25f;
        var fill = albedo * .67f;
        AssertRgb(offPx, shadow);
        AssertRgb(endpointPx, fullLight);
        AssertRgb(bouncePx, bounced);
        AssertRgb(nativePx, shadow + ShareRemainingPalette(fill, fullLight - shadow));
        AssertRgb(combinedPx, bounced + ShareRemainingPalette(fill, fullLight - bounced));
        for (int ch = 0; ch < 3; ch++)
        {
            Assert.True(bouncePx[ch] > offPx[ch], $"Expected GI bounce to lift ch={ch}: bounce={bouncePx[ch]}, off={offPx[ch]}");
            Assert.True(nativePx[ch] > offPx[ch], $"Expected native light to lift ch={ch}: native={nativePx[ch]}, off={offPx[ch]}");
            Assert.True(bouncePx[ch] < endpointPx[ch], $"Expected GI bounce alone below endpoint on ch={ch}: bounce={bouncePx[ch]}, endpoint={endpointPx[ch]}");
            Assert.True(nativePx[ch] < endpointPx[ch], $"Expected native direct alone below endpoint on ch={ch}: native={nativePx[ch]}, endpoint={endpointPx[ch]}");
            Assert.True(combinedPx[ch] >= bouncePx[ch] && combinedPx[ch] >= nativePx[ch],
                $"Expected combined GI + native to stay >= individual fills on ch={ch}: combined={combinedPx[ch]}, bounce={bouncePx[ch]}, native={nativePx[ch]}");
            Assert.True(combinedPx[ch] <= endpointPx[ch] + 1,
                $"Expected combined GI + native never to overshoot endpoint on ch={ch}: combined={combinedPx[ch]}, endpoint={endpointPx[ch]}");
        }
        Assert.InRange(endpointPx[2] - combinedPx[2], -1, 8);
        D3D12OriginalFrameTests.Save("palette-gi-off", off);
        D3D12OriginalFrameTests.Save("palette-gi-bounce", bounce);
        D3D12OriginalFrameTests.Save("palette-gi-native", nativeDirect);
        D3D12OriginalFrameTests.Save("palette-gi-combined", nativeGi);
        gi = gi with { Denoiser = RayGiDenoiser.TemporalSpatial };
        Render(native, "FirstFrame"); Render(native, "None");
        Render(With(source, false, native.Lighting!.Lights.ToArray()), "ReceiverResponseChanged");
        Render(With(source, false, native.Lighting!.Lights.ToArray()), "None");
        Assert.Empty(session.LastDebugMessages);

        void Render(OriginalFrameScene frame, string reason)
        {
            using var output = session.Render(frame, Width, Height, gi);
            Assert.Equal(0, output.Statistics.ReadbackCount);
            Assert.Equal(reason, session.RayGiStatistics!.TemporalResetReason);
        }
        static OriginalFrameOptions sourceOptions() => new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero)
        {
            ModernV2 = NeutralPaletteOptions,
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectionalLightIlluminatesCharacterWhenPrimaryMainLightIsOffAcrossToonAndShadowModes(bool whiteToon)
    {
        using var session = new D3D12FrameSession();
        var template = Surface(primary: -Vector3.UnitZ, neutralFeedback: true);
        var mesh = template.Surface.Snapshot;
        var profile = template.Surface.Profile with { LightAmbient = Vector3.Zero, LightSpecular = Vector3.Zero };
        var binding = whiteToon ? new OriginalStyleMaterialBinding(Vector3.One) : template.Surface.Materials[0];
        var darkCharacter = new OriginalFrameScene(new(mesh, [binding], profile),
            options: template.Options, materials: template.Materials);
        var light = Directional(1.0f, new(1, .8f, .6f)) with { CastShadows = true };

        var baseline = session.Capture(With(darkCharacter, true), Width, Height);
        var basePx = Pixel(baseline);
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, basePx);
        var lit = session.Capture(With(darkCharacter, true, light), Width, Height);
        Assert.Equal(session.Capture(With(darkCharacter, false, light), Width, Height).Rgba, lit.Rgba);
        byte[] pixel = Pixel(lit);
        Assert.True(pixel[0] > 80 && pixel[0] > pixel[1] && pixel[1] > pixel[2], string.Join(",", pixel));

        var gi = new RayGiOptions(LightingMode.SoftwareRayTracing, Strength: 1f, SamplesPerPixel: 4,
            Composition: RayGiComposition.ToonPalette, Denoiser: RayGiDenoiser.TemporalSpatial);
        using (var first = session.Render(With(darkCharacter, true, light), Width, Height, gi))
            Assert.Equal("FirstFrame", session.RayGiStatistics!.TemporalResetReason);
        var mainOn = new OriginalFrameScene(new(mesh, [binding], template.Surface.Profile),
            options: template.Options, materials: template.Materials);
        using (var second = session.Render(With(mainOn, true, light), Width, Height, gi))
            Assert.Equal("ReceiverResponseChanged", session.RayGiStatistics!.TemporalResetReason);
    }

    [Fact]
    public void HumanoidCharacterWithMainLightOffReceivesDirectionalLightInDefaultAndPluginStyles()
    {
        using var session = new D3D12FrameSession();
        string pmdPath = Path.Combine(AppContext.BaseDirectory, "fixtures/humanoid.pmd");
        using var input = File.OpenRead(pmdPath);
        var model = PmdPmxAdapter.Convert(PmdReader.Read(input), Path.GetDirectoryName(pmdPath));
        using var workspace = new EditorProjectWorkspace();
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmdPath, TestContext.Current.CancellationToken);
        var charId = workspace.AddModel(pmdPath, asset, ModelRole.Character);
        var cameraPose = EditorLightPlacement.DefaultCamera;
        var mainOff = new PmmLightPose(Vector3.Zero, new(-.5f, -1, .5f));
        var dirLight = EditorLightPlacement.Create(Guid.NewGuid(), "dir", SceneLightKind.Directional, cameraPose) with { Intensity = 2.0f };

        var baseSnap = workspace.Session!.CaptureRenderSnapshot();
        var baseFrame = D3D12ViewScene.Resolve(baseSnap.Scene, cameraPose, mainOff, null,
            baseSnap.MorphChannels, new(), cameraPose.CreateCamera());
        var baseMmd = session.Capture(baseFrame, Width, Height);

        workspace.EditLighting(new(new SceneLightingSnapshot([dirLight])));
        var litSnap = workspace.Session!.CaptureRenderSnapshot();
        var litFrame = D3D12ViewScene.Resolve(litSnap.Scene, cameraPose, mainOff, null,
            litSnap.MorphChannels, new(), cameraPose.CreateCamera());
        var litMmd = session.Capture(litFrame, Width, Height);

        int maxDiff = 0, litPixels = 0;
        for (int i = 0; i < baseMmd.Rgba.Length; i += 4)
        {
            int d = Math.Max(Math.Abs(litMmd.Rgba[i] - baseMmd.Rgba[i]),
                Math.Max(Math.Abs(litMmd.Rgba[i + 1] - baseMmd.Rgba[i + 1]), Math.Abs(litMmd.Rgba[i + 2] - baseMmd.Rgba[i + 2])));
            if (d > maxDiff) maxDiff = d;
            if (d > 8) litPixels++;
        }
        Assert.True(maxDiff > 50 && litPixels > 20, $"maxDiff={maxDiff}, litPixels={litPixels}");

        var styledBase = D3D12ViewRenderingStyles.Resolve(baseFrame, TestStylePlugins.AllPresetCatalog,
            [new(charId, new("star-rail"), ModelRole.Character, 0, baseFrame.Surface.Snapshot.Materials.Count, true)],
            styleCatalog: TestStylePlugins.AllViewCatalog);
        var styledLit = D3D12ViewRenderingStyles.Resolve(litFrame, TestStylePlugins.AllPresetCatalog,
            [new(charId, new("star-rail"), ModelRole.Character, 0, litFrame.Surface.Snapshot.Materials.Count, true)],
            styleCatalog: TestStylePlugins.AllViewCatalog);
        var sBase = session.Capture(styledBase.Scene, Width, Height, surfaceStyles: styledBase.SurfaceStyles);
        var sLit = session.Capture(styledLit.Scene, Width, Height, surfaceStyles: styledLit.SurfaceStyles);
        Assert.NotEqual(sBase.Rgba, sLit.Rgba);
        Assert.Empty(session.LastDebugMessages);
        D3D12OriginalFrameTests.Save("palette-humanoid-mmd-base", baseMmd);
        D3D12OriginalFrameTests.Save("palette-humanoid-mmd-lit", litMmd);
        D3D12OriginalFrameTests.Save("palette-humanoid-starrail-base", sBase);
        D3D12OriginalFrameTests.Save("palette-humanoid-starrail-lit", sLit);
    }

    [Fact]
    public void DefaultMmdPaletteAndNativeFillPreserveTheExpectedToonBands()
    {
        using var session = new D3D12FrameSession();
        // Default MMD light (LightAmbient ~ 154/255 = 0.602) with an authored RGB shadow ramp.
        var vertices = new SceneVertex[]
        {
            new(new(-1f, -1f, 0f), -Vector3.UnitZ, Vector2.Zero),
            new(new( 0f, -1f, 0f), -Vector3.UnitZ, Vector2.Zero),
            new(new( 0f,  1f, 0f), -Vector3.UnitZ, Vector2.Zero),
            new(new(-1f,  1f, 0f), -Vector3.UnitZ, Vector2.Zero),
            new(new( 0f, -1f, 0f), Vector3.UnitZ, Vector2.Zero),
            new(new( 1f, -1f, 0f), Vector3.UnitZ, Vector2.Zero),
            new(new( 1f,  1f, 0f), Vector3.UnitZ, Vector2.Zero),
            new(new( 0f,  1f, 0f), Vector3.UnitZ, Vector2.Zero),
        };
        var mat = new SceneMaterial("DefaultMmdCloth", 0, 12, new(0.85f, 0.45f, 0.35f, 1f), Vector3.Zero, new(0.25f), 8f);
        var mesh = new SceneSnapshot(vertices, [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6], [mat],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, .1f, 30, LeftHanded: true), lightDirection: -Vector3.UnitZ);
        var profile = new OriginalStyleProfile(new(0.602f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp);
        var source = new OriginalFrameScene(new(mesh, [new(new(0.45f, 0.35f, 0.40f))], profile),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero),
            materials: [new(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth, PreserveDirectLightPalette = true }]);

        var defaultMmd = session.Capture(source, Width, Height);
        // Directional fill along +Z hits the shadow-facing half without changing the lit half.
        var nativeFill = Directional(0.55f, new(1f, 0.9f, 0.8f)) with { Rotation = Quaternion.Identity };
        var withNative = session.Capture(With(source, true, nativeFill), Width, Height);

        // Lit half (facing -Z) stays brighter than shadowed half (facing +Z), and native light lifts all 3 channels of shadow without clipping lit palette.
        var litSide = defaultMmd.Rgba.AsSpan((Height / 2 * Width + Width / 4) * 4, 4).ToArray();
        var shadSide = defaultMmd.Rgba.AsSpan((Height / 2 * Width + 3 * Width / 4) * 4, 4).ToArray();
        var filledLit = withNative.Rgba.AsSpan((Height / 2 * Width + Width / 4) * 4, 4).ToArray();
        var filledShad = withNative.Rgba.AsSpan((Height / 2 * Width + 3 * Width / 4) * 4, 4).ToArray();

        // Check default tone conversion against a CPU curve applied to separately captured,
        // ungraded samples. The other fixtures independently check the lighting math.
        var referenceOptions = source.Options! with { ModernV2 = new(ModernV2ToneMappingMode.None) };
        var referenceScene = new OriginalFrameScene(source.Surface, options: referenceOptions, materials: source.Materials);
        var raw = session.Capture(referenceScene, Width, Height);
        var rawFill = session.Capture(With(referenceScene, true, nativeFill), Width, Height);
        int left = (Height / 2 * Width + Width / 4) * 4;
        int right = (Height / 2 * Width + 3 * Width / 4) * 4;
        AssertRgb(litSide, DefaultGamutMap(raw.Rgba.AsSpan(left, 4)));
        AssertRgb(shadSide, DefaultGamutMap(raw.Rgba.AsSpan(right, 4)));
        AssertRgb(filledShad, DefaultGamutMap(rawFill.Rgba.AsSpan(right, 4)));
        Assert.Equal(litSide, filledLit);
        for (int ch = 0; ch < 3; ch++)
        {
            Assert.True(litSide[ch] > shadSide[ch] + 15,
                $"Expected default MMD cel contrast on ch={ch}: lit={litSide[ch]}, shadow={shadSide[ch]}");
            Assert.True(filledShad[ch] > shadSide[ch] + 5,
                $"Expected native fill to lift shadow on ch={ch}: before={shadSide[ch]}, after={filledShad[ch]}");
        }
        Assert.Empty(session.LastDebugMessages);

        D3D12OriginalFrameTests.Save("palette-default-mmd-cel", defaultMmd);
        D3D12OriginalFrameTests.Save("palette-default-mmd-native-fill", withNative);
    }

    private const float PrimaryUnit = .5f / .602f;

    private static Vector3 CharacterCel(Vector3 albedo, float noL)
    {
        float lit = Smooth(-.04f, .58f, noL);
        Vector3 ramp = Vector3.Lerp(DecodeSrgb(Toon), Vector3.One, Smooth(.45f, .55f, lit));
        return albedo * ramp * (PrimaryUnit * float.Lerp(.92f, 1.05f, lit));
    }

    private static Vector3 ShareRemainingPalette(Vector3 fill, Vector3 remaining) =>
        fill * Math.Clamp(Math.Min(remaining.X / fill.X, Math.Min(remaining.Y / fill.Y, remaining.Z / fill.Z)), 0f, 1f);

    private static float Smooth(float a, float b, float v)
    {
        float t = Math.Clamp((v - a) / (b - a), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static Vector3 DecodeSrgb(Vector3 rgb)
    {
        static float Decode(float x) => x <= .04045f ? x / 12.92f : MathF.Pow((x + .055f) / 1.055f, 2.4f);
        return new(Decode(rgb.X), Decode(rgb.Y), Decode(rgb.Z));
    }

    private static Vector3 DefaultGamutMap(ReadOnlySpan<byte> sample)
    {
        var hdr = DecodeSrgb(new Vector3(sample[0], sample[1], sample[2]) / 255f);
        float peak = Math.Max(hdr.X, Math.Max(hdr.Y, hdr.Z));
        Assert.InRange(peak, .001f, .85f); // no clipped samples or highlight-desaturation branch
        const float toe = .12f, shoulder = .12f + (1f - .12f) * .64f;
        float mapped = peak > shoulder ? 1f - (1f - shoulder) * MathF.Exp(-(peak - shoulder) / (1f - shoulder))
            : float.Lerp(toe * MathF.Pow(peak / toe, 1.04f), peak, Smooth(0f, toe, peak));
        return hdr * (mapped / peak);
    }

    private static void AssertRgb(byte[] actual, Vector3 linear)
    {
        static float Encode(float x) => x <= .0031308f ? 12.92f * x : 1.055f * MathF.Pow(x, 1f / 2.4f) - .055f;
        for (int i = 0; i < 3; i++)
        {
            float expected = 255f * Encode(Math.Clamp(linear[i], 0f, 1f));
            Assert.True(Math.Abs(actual[i] - expected) <= 1.1f,
                $"Channel {i}: expected {expected:F2}, got [{string.Join(", ", actual)}]; linear reference {linear}.");
        }
    }

    private static OriginalFrameScene Surface(Vector3? normal = null, Vector3? primary = null, float alpha = 1,
        bool decorated = false, bool neutralFeedback = false)
    {
        var n = normal ?? -Vector3.UnitZ;
        SceneVertex[] vertices = [new(new(-.8f, -.6f, 0), n, Vector2.Zero), new(new(.8f, -.6f, 0), n, Vector2.Zero),
            new(new(.8f, .6f, 0), n, Vector2.Zero), new(new(-.8f, .6f, 0), n, Vector2.Zero)];
        var material = new SceneMaterial("ordinary MMD palette", 0, 6, new(Diffuse, alpha),
            decorated ? new(.08f, .04f, .02f) : Vector3.Zero, Vector3.Zero, 0);
        var mesh = new SceneSnapshot(vertices, [0, 2, 1, 0, 3, 2], [material],
            decorated ? [new("authored add sphere", 1, 1, [96, 64, 32, 255])] : [],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, .1f, 30), lightDirection: primary ?? Vector3.UnitX);
        return new(new(mesh, [decorated ? new(Toon, 0, OriginalSphereMode.Add) : new(Toon)],
            new(new(.5f), Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero)
            {
                ModernV2 = neutralFeedback ? NeutralPaletteOptions : null,
            });
    }

    private static readonly ModernV2Options NeutralPaletteOptions = new(ModernV2ToneMappingMode.None, LightingFeedback: new(
        ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
        TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f) { SurfaceResponse = 0f });

    private static NativeSceneLight Directional(float intensity, Vector3? color = null) => new(Guid.NewGuid(), "native fill",
        SceneLightKind.Directional, Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI),
        color ?? Vector3.One, intensity, 30, CastShadows: false);
    private static OriginalFrameScene With(OriginalFrameScene source, bool selected, params NativeSceneLight[] lights) => new(source.Surface,
        source.Outline, source.OutlineOptions, source.Options, source.Materials.Select(flags => flags with
        { PreserveDirectLightPalette = selected }), new(lights), source.EditorOverlay);
    private static byte[] Pixel(RenderedFrame frame) => frame.Rgba.AsSpan((Height / 2 * Width + Width / 2) * 4, 4).ToArray();
    private static void AssertCoverage(RenderedFrame left, RenderedFrame right)
    {
        for (int offset = 3; offset < left.Rgba.Length; offset += 4) Assert.Equal(left.Rgba[offset], right.Rgba[offset]);
    }
}
