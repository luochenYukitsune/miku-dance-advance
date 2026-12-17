// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput;
using Vortice.Direct3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

/// <summary>
/// GPU verification tests for Modern V2 Direction C (Stylized Pseudo-PBR Anime):
/// - 6-mip GGX prefiltered specular sky cubemap baking without D3D12 debug errors
/// - Colored sky IBL differentiation across Metal vs matte Cloth while keeping Face specular-invariant
/// - Controlled specular differentiation on Leather and SilkSatin vs matte Cloth
/// - Backlit translucency lift on LaceSheer
/// - Native scene-light specular glint on Metal while Face remains matte-cel without oily specular
/// </summary>
[Collection(RayGiTimingEnvironmentCollection.Name)]
[Trait("Category", "Gpu")]
public sealed partial class ModernV2DirectionCGpuTests
{
    private const int Width = 192;
    private const int Height = 120;

    [Fact]
    public void SkyPrefilterCubemap_BakesSixMipsAcrossSourcesWithZeroDebugMessages()
    {
        var frame = CreateQuadScene(
            [new("Armor_Metal", MaterialSemanticRole.Metal, new(0.6f, 0.6f, 0.6f, 1f), Vector3.One, 32f)],
            lightDirection: -Vector3.UnitZ,
            lightAmbient: new(0.1f));

        byte[] eqPx = [30, 180, 255, 255, 30, 180, 255, 255, 30, 180, 255, 255, 30, 180, 255, 255];
        var eqSky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "dc-eq-cyan",
            SourceKind: D3D12SkyEnvironmentSourceKind.Equirectangular,
            EquirectangularTexture: new("dc-eq-tex", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, eqPx),
            AllowCharacterDiffuseAmbient: true,
            RenderBackground: true,
            MaterialRoles: [D3D12SkyMaterialRole.Character]);

        byte[] facePx = [255, 160, 40, 255, 255, 160, 40, 255, 255, 160, 40, 255, 255, 160, 40, 255];
        var cubeSky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "dc-cube-warm",
            SourceKind: D3D12SkyEnvironmentSourceKind.Cubemap,
            CubemapFaces: Enumerable.Range(0, 6)
                .Select(i => new D3D12PluginInlineTexture($"dc-cube-face-{i}", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, facePx))
                .ToArray(),
            AllowCharacterDiffuseAmbient: true,
            RenderBackground: true,
            MaterialRoles: [D3D12SkyMaterialRole.Character]);

        var procSky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "dc-proc-sky",
            SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return lerp(float3(0.15, 0.35, 0.85), float3(0.4, 0.8, 1.0), saturate(dir.y * 0.5 + 0.5)); }",
            AllowCharacterDiffuseAmbient: true,
            RenderBackground: true,
            MaterialRoles: [D3D12SkyMaterialRole.Character]);

        // Verify 6-mip prefilter cubemap resource allocation & baking directly on D3D12SkyEnvironmentPass.
        using (var runtime = new D3D12GpuRuntime())
        using (var cache = new D3D12GpuCache(runtime))
        {
            AssertDebugLayerWhenRequested(runtime);
            var skyPass = new D3D12SkyEnvironmentPass(runtime, cache);
            foreach (var sky in new[] { eqSky, cubeSky, procSky })
            {
                var ctx = runtime.Begin();
                try
                {
                    var diffuseOnly = skyPass.Prepare(ctx, frame, sky, needsSpecular: false);
                    Assert.NotNull(diffuseOnly);
                    Assert.Null(diffuseOnly.PrefilteredSpecularCube);
                    Assert.Equal(0, diffuseOnly.PrefilteredMipLevels);
                    var prepared = skyPass.Prepare(ctx, frame, sky, needsSpecular: true);
                    Assert.NotNull(prepared);
                    Assert.Equal(6, prepared!.PrefilteredMipLevels);
                    Assert.NotNull(prepared.PrefilteredSpecularCube);
                    var desc = prepared.PrefilteredSpecularCube.Description;
                    Assert.Equal((ushort)6, desc.MipLevels);
                    Assert.Equal(128UL, desc.Width);
                    Assert.Equal(128, desc.Height);
                    Assert.Equal((ushort)6, desc.DepthOrArraySize);
                    Assert.Same(diffuseOnly.RadianceCube, prepared.RadianceCube);
                    Assert.Same(diffuseOnly.IrradianceCube, prepared.IrradianceCube);
                    ulong extraBytes = D3D12SkyEnvironmentPass.Measure(runtime, sky, needsSpecular: true)
                        - D3D12SkyEnvironmentPass.Measure(runtime, sky, needsSpecular: false);
                    Assert.Equal(runtime.Device.GetResourceAllocationInfo(0, [desc]).SizeInBytes, extraBytes);
                    TestContext.Current.TestOutputHelper?.WriteLine($"Specular sky reservation {extraBytes} bytes");
                    runtime.Wait(runtime.Submit());
                    if (runtime.DebugQueue is { } debugQueue)
                        Assert.Equal(0UL, debugQueue.NumStoredMessages);
                }
                catch
                {
                    runtime.Abort();
                    throw;
                }
            }
        }

        // Verify full ModernV2 frame capture with all three sky source kinds produces zero D3D12 debug messages.
        using var session = new D3D12FrameSession();
        foreach (var sky in new[] { eqSky, cubeSky, procSky })
        {
            var captured = CaptureChecked(session, frame, skyEnvironment: sky);
            Assert.Equal(Width * Height * 4, captured.Rgba.Length);
        }
    }

    [Fact]
    public void ColoredSkyIbl_MetalReflectsBrightSkyMoreThanCloth_WhileFaceRemainsSpecularInvariant()
    {
        var specs = new QuadMaterialSpec[]
        {
            new("Armor_Metal", MaterialSemanticRole.Metal, new(0.72f, 0.72f, 0.72f, 1f), Vector3.One, 32f),
            new("Dress_Cloth", MaterialSemanticRole.Cloth, new(0.72f, 0.72f, 0.72f, 1f), Vector3.One, 32f),
            new("Face_Skin", MaterialSemanticRole.Face, new(0.72f, 0.72f, 0.72f, 1f), Vector3.One, 64f),
        };
        Assert.Equal(MaterialSurfaceClass.Metal, MaterialSemanticClassifier.ClassifySurfaceClass(new("Armor_Metal", 0, 6, Vector4.One, Vector3.Zero, Vector3.One, 32f), MaterialSemanticRole.Metal));
        Assert.Equal(MaterialSurfaceClass.Cloth, MaterialSemanticClassifier.ClassifySurfaceClass(new("Dress_Cloth", 0, 6, Vector4.One, Vector3.Zero, Vector3.One, 32f), MaterialSemanticRole.Cloth));
        Assert.Equal(MaterialSurfaceClass.Face, MaterialSemanticClassifier.ClassifySurfaceClass(new("Face_Skin", 0, 6, Vector4.One, Vector3.Zero, Vector3.One, 64f), MaterialSemanticRole.Face));

        var backPrimaryLight = Vector3.Normalize(new Vector3(0f, 0.25f, 0.97f));
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "dc-colored-cyan-sky",
            SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.08, 0.65, 1.0); }",
            Intensity: 2.0f,
            AllowCharacterDiffuseAmbient: true,
            RenderBackground: false,
            MaterialRoles: [D3D12SkyMaterialRole.Character, D3D12SkyMaterialRole.Character, D3D12SkyMaterialRole.Character]);

        var sceneSpecOff = CreateQuadScene(specs, backPrimaryLight, new(0.05f), charSpecularIblStrength: 0f);
        var sceneSpecOn = CreateQuadScene(specs, backPrimaryLight, new(0.05f), charSpecularIblStrength: 1.0f);

        using var session = new D3D12FrameSession();
        var offImg = CaptureChecked(session, sceneSpecOff, skyEnvironment: sky);
        var onImg = CaptureChecked(session, sceneSpecOn, skyEnvironment: sky);

        var metalOff = SampleQuadCenter(offImg, 0, specs.Length);
        var metalOn = SampleQuadCenter(onImg, 0, specs.Length);
        var clothOff = SampleQuadCenter(offImg, 1, specs.Length);
        var clothOn = SampleQuadCenter(onImg, 1, specs.Length);
        var faceOff = SampleQuadCenter(offImg, 2, specs.Length);
        var faceOn = SampleQuadCenter(onImg, 2, specs.Length);

        int metalBlueDelta = metalOn[2] - metalOff[2];
        int clothBlueDelta = clothOn[2] - clothOff[2];
        Assert.True(metalBlueDelta > 25,
            $"Metal must strongly reflect bright cyan/blue sky IBL: off=({string.Join(",", metalOff)}), on=({string.Join(",", metalOn)})");
        Assert.True(metalBlueDelta > clothBlueDelta + 15,
            $"Metal sky specular reflection ({metalBlueDelta}) must significantly exceed matte Cloth ({clothBlueDelta}).");
        Assert.True(metalOn[2] > metalOn[0] + 15,
            $"Metal must pick up sky cyan/blue hue over R: on=({string.Join(",", metalOn)})");

        // Face must remain completely invariant to sky specular IBL (zero oily plastic reflection).
        Assert.Equal(faceOff[0], faceOn[0]);
        Assert.Equal(faceOff[1], faceOn[1]);
        Assert.Equal(faceOff[2], faceOn[2]);
    }

    [Fact]
    public void LeatherAndSilkSatin_ShowControlledSpecularDifferentiationVsMatteCloth()
    {
        var specs = new QuadMaterialSpec[]
        {
            new("Dress_Cloth", MaterialSemanticRole.Cloth, new(0.35f, 0.35f, 0.35f, 1f), new(0.25f), 16f),
            new("Belt_Leather", MaterialSemanticRole.Cloth, new(0.35f, 0.35f, 0.35f, 1f), new(0.25f), 16f),
            new("Ribbon_SilkSatin", MaterialSemanticRole.Cloth, new(0.35f, 0.35f, 0.35f, 1f), new(0.25f), 16f),
            new("Armor_Metal", MaterialSemanticRole.Metal, new(0.65f, 0.65f, 0.65f, 1f), new(0.25f), 16f),
        };
        Assert.Equal(MaterialSurfaceClass.Cloth, MaterialSemanticClassifier.ClassifySurfaceClass(new("Dress_Cloth", 0, 6, Vector4.One, Vector3.Zero, new(0.25f), 16f), MaterialSemanticRole.Cloth));
        Assert.Equal(MaterialSurfaceClass.Leather, MaterialSemanticClassifier.ClassifySurfaceClass(new("Belt_Leather", 0, 6, Vector4.One, Vector3.Zero, new(0.25f), 16f), MaterialSemanticRole.Cloth));
        Assert.Equal(MaterialSurfaceClass.SilkSatin, MaterialSemanticClassifier.ClassifySurfaceClass(new("Ribbon_SilkSatin", 0, 6, Vector4.One, Vector3.Zero, new(0.25f), 16f), MaterialSemanticRole.Cloth));
        Assert.Equal(MaterialSurfaceClass.Metal, MaterialSemanticClassifier.ClassifySurfaceClass(new("Armor_Metal", 0, 6, Vector4.One, Vector3.Zero, new(0.25f), 16f), MaterialSemanticRole.Metal));

        var tiltedNormal = Vector3.Normalize(new Vector3(0.18f, 0.12f, -0.97f));
        var backPrimaryLight = Vector3.Normalize(new Vector3(0f, 0.25f, 0.97f));
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "dc-studio-sky",
            SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: """
                float3 MdaSampleProceduralSky(float3 dir) {
                    float lobe = pow(saturate(dot(normalize(dir), normalize(float3(0.25, 0.2, -0.95)))), 8.0);
                    return float3(0.30, 0.34, 0.40) + float3(1.6, 1.55, 1.5) * lobe;
                }
                """,
            Intensity: 1.8f,
            AllowCharacterDiffuseAmbient: true,
            RenderBackground: false,
            MaterialRoles: Enumerable.Repeat(D3D12SkyMaterialRole.Character, specs.Length).ToArray());

        var sceneOff = CreateQuadScene(specs, backPrimaryLight, new(0.05f), normal: tiltedNormal, charSpecularIblStrength: 0f);
        var sceneOn = CreateQuadScene(specs, backPrimaryLight, new(0.05f), normal: tiltedNormal, charSpecularIblStrength: 1.0f);

        using var session = new D3D12FrameSession();
        var offImg = CaptureChecked(session, sceneOff, skyEnvironment: sky);
        var onImg = CaptureChecked(session, sceneOn, skyEnvironment: sky);

        double clothDelta = LumaDelta(SampleQuadCenter(offImg, 0, specs.Length), SampleQuadCenter(onImg, 0, specs.Length));
        double leatherDelta = LumaDelta(SampleQuadCenter(offImg, 1, specs.Length), SampleQuadCenter(onImg, 1, specs.Length));
        double silkDelta = LumaDelta(SampleQuadCenter(offImg, 2, specs.Length), SampleQuadCenter(onImg, 2, specs.Length));
        double metalDelta = LumaDelta(SampleQuadCenter(offImg, 3, specs.Length), SampleQuadCenter(onImg, 3, specs.Length));

        Assert.True(leatherDelta > clothDelta + 4.0,
            $"Leather specular IBL lift ({leatherDelta:F2}) must exceed matte Cloth ({clothDelta:F2}).");
        Assert.True(silkDelta > clothDelta + 4.0,
            $"SilkSatin specular IBL lift ({silkDelta:F2}) must exceed matte Cloth ({clothDelta:F2}).");
        Assert.True(metalDelta > leatherDelta && metalDelta > silkDelta,
            $"Leather ({leatherDelta:F2}) and SilkSatin ({silkDelta:F2}) specular must remain controlled below Metal ({metalDelta:F2}).");
    }

    [Fact]
    public void LaceSheer_ShowsMeasurableBacklitTranslucencyLift()
    {
        var specs = new QuadMaterialSpec[]
        {
            new("Sleeve_Lace", MaterialSemanticRole.Cloth, new(0.60f, 0.55f, 0.65f, 1f), new(0.1f), 12f),
            new("Dress_Cloth", MaterialSemanticRole.Cloth, new(0.60f, 0.55f, 0.65f, 1f), new(0.1f), 12f),
        };
        Assert.Equal(MaterialSurfaceClass.LaceSheer, MaterialSemanticClassifier.ClassifySurfaceClass(new("Sleeve_Lace", 0, 6, Vector4.One, Vector3.Zero, new(0.1f), 12f), MaterialSemanticRole.Cloth));
        Assert.Equal(MaterialSurfaceClass.Cloth, MaterialSemanticClassifier.ClassifySurfaceClass(new("Dress_Cloth", 0, 6, Vector4.One, Vector3.Zero, new(0.1f), 12f), MaterialSemanticRole.Cloth));

        // Primary light shines from behind (+Z toward -Z, so lightDir = +Z, opposite to quad normal -Z).
        var backlitDir = Vector3.Normalize(new Vector3(0f, 0.08f, 0.996f));
        var brightBacklit = CreateQuadScene(specs, backlitDir, lightAmbient: new(0.9f), lightSpecular: Vector3.One);
        var darkBacklit = CreateQuadScene(specs, backlitDir, lightAmbient: new(0.05f), lightSpecular: Vector3.Zero);

        using var session = new D3D12FrameSession();
        var darkImg = CaptureChecked(session, darkBacklit);
        var litImg = CaptureChecked(session, brightBacklit);

        var laceDark = SampleQuadCenter(darkImg, 0, specs.Length);
        var laceLit = SampleQuadCenter(litImg, 0, specs.Length);
        var clothLit = SampleQuadCenter(litImg, 1, specs.Length);

        double laceBacklitLift = LumaDelta(laceDark, laceLit);
        double laceVsClothLuma = Luma(laceLit) - Luma(clothLit);

        Assert.True(laceBacklitLift > 8.0,
            $"LaceSheer must show measurable backlit translucency lift under backlight: dark=({string.Join(",", laceDark)}), lit=({string.Join(",", laceLit)})");
        Assert.True(laceVsClothLuma > 6.0,
            $"Backlit LaceSheer ({string.Join(",", laceLit)}) must be measurably brighter than opaque Cloth ({string.Join(",", clothLit)}).");
    }

    [Fact]
    public void NativeSceneLight_MetalCatchesSpecularGlint_WhileFaceDoesNot()
    {
        var specs = new QuadMaterialSpec[]
        {
            new("Armor_Metal", MaterialSemanticRole.Metal, new(0.45f, 0.45f, 0.45f, 1f), Vector3.One, 32f),
            new("Face_Plain", MaterialSemanticRole.Face, new(0.45f, 0.45f, 0.45f, 1f), Vector3.Zero, 0f),
            new("Face_HighSpec", MaterialSemanticRole.Face, new(0.45f, 0.45f, 0.45f, 1f), Vector3.One, 64f),
            new("Dress_Cloth", MaterialSemanticRole.Cloth, new(0.45f, 0.45f, 0.45f, 1f), Vector3.Zero, 1f),
        };

        // Light travels along +Z (towardPosZ: L = -Z, aligned with view V = -Z and normal N = -Z -> N·H = 1.0).
        var towardPosZ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
        var nativeKey = new NativeSceneLight(
            Guid.NewGuid(),
            "StudioKey",
            SceneLightKind.Directional,
            Vector3.Zero,
            towardPosZ,
            new(1.0f, 0.92f, 0.80f),
            Intensity: 1.8f);

        var unlitScene = CreateQuadScene(specs, Vector3.UnitY, lightAmbient: new(0.03f));
        var litScene = CreateQuadScene(specs, Vector3.UnitY, lightAmbient: new(0.03f), nativeLights: [nativeKey]);

        using var session = new D3D12FrameSession();
        var unlitImg = CaptureChecked(session, unlitScene);
        var litImg = CaptureChecked(session, litScene);

        var metalUnlit = SampleQuadCenter(unlitImg, 0, specs.Length);
        var metalLit = SampleQuadCenter(litImg, 0, specs.Length);
        var facePlainLit = SampleQuadCenter(litImg, 1, specs.Length);
        var faceHighSpecLit = SampleQuadCenter(litImg, 2, specs.Length);
        var clothLit = SampleQuadCenter(litImg, 3, specs.Length);

        // Metal catches a strong specular glint from the native light, significantly exceeding matte Cloth.
        double metalGlintLift = LumaDelta(metalUnlit, metalLit);
        Assert.True(metalGlintLift > 40.0,
            $"Metal must catch bright specular glint from native light: unlit=({string.Join(",", metalUnlit)}), lit=({string.Join(",", metalLit)})");
        Assert.True(Luma(metalLit) > Luma(clothLit) + 15.0,
            $"Metal native-light specular glint ({string.Join(",", metalLit)}) must exceed matte Cloth ({string.Join(",", clothLit)}).");

        // Face must NOT catch specular glint from native lights regardless of authored Specular/Shininess.
        Assert.Equal(facePlainLit[0], faceHighSpecLit[0]);
        Assert.Equal(facePlainLit[1], faceHighSpecLit[1]);
        Assert.Equal(facePlainLit[2], faceHighSpecLit[2]);
    }

    [Fact]
    public void RasterRoom_IndirectLightRetainsNearbyLampColorOnOppositeWalls()
    {
        var wall = new QuadMaterialSpec("Wall", MaterialSemanticRole.Stage, new(0.65f, 0.65f, 0.65f, 1), Vector3.Zero, 1);
        var frame = CreateQuadScene([wall, wall], Vector3.UnitZ, new(0.30f), normal: -Vector3.UnitY);
        var flags = frame.Materials.Select(m => m with { UseSceneLighting = true, PhysicalStage = true });
        var warm = new NativeSceneLight(Guid.NewGuid(), "Warm", SceneLightKind.Point,
            new(-1.3f, 1.8f, -0.5f), Quaternion.Identity, new(1, 0.7f, 0.3f), Intensity: 2, Range: 12, CastShadows: false);
        var cool = warm with { Id = Guid.NewGuid(), Position = new(1.3f, 1.8f, -0.5f), Color = new(0.3f, 0.7f, 1) };
        using var session = new D3D12FrameSession();
        RenderedFrame Capture(NativeSceneLight left, NativeSceneLight right) => CaptureChecked(session,
            new OriginalFrameScene(frame.Surface, options: frame.Options, materials: flags,
                lighting: new SceneLightingSnapshot([left, right])));
        var original = Capture(warm, cool);
        var swapped = Capture(warm with { Position = cool.Position }, cool with { Position = warm.Position });
        for (int i = 0; i < 2; i++)
        {
            var a = SampleQuadCenter(original, i, 2);
            var b = SampleQuadCenter(swapped, i, 2);
            var (red, blue) = i == 0 ? (a, b) : (b, a);
            Assert.True(red[0] > red[2] + 14 && blue[2] > blue[0] + 14,
                $"Expected local color in the indirect field, got warm {red[0]}/{red[2]}, cool {blue[0]}/{blue[2]}");
            Assert.InRange(Luma(red), 70, 230);
            Assert.InRange(Luma(blue), 70, 230);
        }
    }

    [Fact]
    public void RasterRoom_WhiteLampsPreserveDyeAwayFromSpecularPeaks()
    {
        QuadMaterialSpec[] surfaces =
        [
            new("Silk", MaterialSemanticRole.Cloth, new(0.32f, 0.006f, 0.018f, 1), Vector3.Zero, 8),
            new("Leather", MaterialSemanticRole.Cloth, new(0.024f, 0.018f, 0.06f, 1), Vector3.Zero, 8),
            new("Wall", MaterialSemanticRole.Stage, Vector4.One, Vector3.Zero, 1),
        ];
        var frame = CreateQuadScene(surfaces, Vector3.UnitZ, new(0.32f));
        var flags = frame.Materials.Select(m => m.SemanticRole == MaterialSemanticRole.Stage
            ? m with { UseSceneLighting = true, PhysicalStage = true }
            : m with { PreserveDirectLightPalette = true });
        var lamps = new[] { -1f, 1f }.Select(x => new NativeSceneLight(Guid.NewGuid(), "Lamp",
            SceneLightKind.Point, new(2 * x, 4, -5), Quaternion.Identity, Vector3.One, Intensity: 3,
            Range: 24, CastShadows: false));
        using var session = new D3D12FrameSession();
        var image = CaptureChecked(session, new OriginalFrameScene(frame.Surface, options: frame.Options,
            materials: flags, lighting: new SceneLightingSnapshot(lamps.ToArray())));
        var silk = SampleQuadCenter(image, 0, 3);
        var leather = SampleQuadCenter(image, 1, 3);
        Assert.True(silk[0] > 3 * silk[1] && leather[2] > leather[0] * 1.25,
            $"Expected red silk and indigo leather, got {silk[0]}/{silk[1]}/{silk[2]} and {leather[0]}/{leather[1]}/{leather[2]}");
    }

    [Fact]
    public void RasterRoom_ClothKeepsACelBreakUnderOverlappingLamps()
    {
        // A fold under a ceiling key and a weaker opposing fill. Even with the
        // primary light behind it, the fold should have two readable planes.
        float[] slopes = [-0.32f, -0.12f, 0.08f, 0.28f, 0.48f, 0.68f, 0.88f];
        var surfaces = slopes.Select(_ => new QuadMaterialSpec("Cloth", MaterialSemanticRole.Cloth,
            new(0.32f, 0.32f, 0.32f, 1), Vector3.Zero, 1)).ToList();
        surfaces.Add(new("Wall", MaterialSemanticRole.Stage, Vector4.One, Vector3.Zero, 1));
        var frame = CreateQuadScene(surfaces, Vector3.UnitZ, new(0.32f), charSpecularIblStrength: 0);
        var source = frame.Surface.Snapshot;
        var vertices = source.Vertices.ToArray();
        for (int i = 0; i < slopes.Length; i++)
        {
            float y = slopes[i];
            for (int j = i * 4; j < i * 4 + 4; j++)
                vertices[j] = vertices[j] with { Normal = new(0, y, -MathF.Sqrt(1 - y * y)) };
        }
        var mesh = new SceneSnapshot(vertices, source.Indices.ToArray(), source.Materials,
            camera: source.Camera, lightDirection: source.LightDirection);
        var flags = frame.Materials.Select(m => m.SemanticRole == MaterialSemanticRole.Stage
            ? m with { UseSceneLighting = true, PhysicalStage = true }
            : m with { PreserveDirectLightPalette = true });
        var key = new NativeSceneLight(Guid.NewGuid(), "Key", SceneLightKind.Point, new(0, 12, -2),
            Quaternion.Identity, Vector3.One, Intensity: 3f, Range: 38f, CastShadows: false);
        var fill = key with { Id = Guid.NewGuid(), Position = new(0, -10, -3), Intensity = 0.65f };
        using var session = new D3D12FrameSession();
        var on = CaptureChecked(session, new OriginalFrameScene(new(mesh, frame.Surface.Materials, frame.Surface.Profile),
            options: frame.Options, materials: flags, lighting: new SceneLightingSnapshot([key, fill])));
        var levels = Enumerable.Range(0, slopes.Length).Select(i => Luma(SampleQuadCenter(on, i, surfaces.Count))).ToArray();
        double span = levels[^1] - levels[0];
        double step = levels.Zip(levels.Skip(1), (a, b) => b - a).Max();
        string samples = string.Join(", ", levels.Select(y => y.ToString("F1")));
        Assert.True(span > 32 && step > span * 0.45, $"Expected a distinct cel break, got {samples}");
    }

    [Fact]
    public void RasterRoom_LampsLightAwayFacingWallsWithoutClippingTheFloorOrGrayingSkin()
    {
        var materials = new QuadMaterialSpec[]
        {
            new("Wall", MaterialSemanticRole.Stage, new(0.6f, 0.6f, 0.6f, 1), Vector3.Zero, 1),
            new("Floor", MaterialSemanticRole.Stage, new(0.6f, 0.6f, 0.6f, 1), Vector3.Zero, 1),
            new("Skin", MaterialSemanticRole.Skin, new(0.9f, 0.7f, 0.65f, 1), Vector3.Zero, 1),
        };
        var frame = CreateQuadScene(materials, Vector3.UnitZ, new(0.25f));
        var original = frame.Surface.Snapshot;
        var vertices = original.Vertices.ToArray();
        for (int i = 0; i < 4; i++)
            vertices[i] = vertices[i] with { Normal = -Vector3.UnitY };
        for (int i = 4; i < 8; i++)
            vertices[i] = vertices[i] with { Normal = Vector3.UnitY };
        var mesh = new SceneSnapshot(vertices, original.Indices.ToArray(), original.Materials,
            camera: original.Camera, lightDirection: original.LightDirection);
        var flags = frame.Materials.Select(m => m.SemanticRole == MaterialSemanticRole.Stage
            ? m with { UseSceneLighting = true, PhysicalStage = true }
            : m with { PreserveDirectLightPalette = true });
        var lights = new[] { -1f, 1f }.Select(x => new NativeSceneLight(Guid.NewGuid(), "Lamp",
            SceneLightKind.Point, new(x, 4, -2), Quaternion.Identity, Vector3.One, Intensity: 3f,
            Range: 16f, CastShadows: false)).ToArray();
        using var session = new D3D12FrameSession();
        RenderedFrame Capture(NativeSceneLight[] lamps) => CaptureChecked(session, new OriginalFrameScene(
            new(mesh, frame.Surface.Materials, frame.Surface.Profile), options: frame.Options,
            materials: flags, lighting: new SceneLightingSnapshot(lamps)));
        var off = Capture([]);
        var on = Capture(lights);
        double wall = Luma(SampleQuadCenter(on, 0, 3));
        double floor = Luma(SampleQuadCenter(on, 1, 3));
        var skin = SampleQuadCenter(on, 2, 3);
        Assert.True(wall > Luma(SampleQuadCenter(off, 0, 3)) + 30);
        Assert.InRange(floor, wall + 20, 244);
        Assert.True(skin[0] > skin[2] + 15 && Luma(skin) > Luma(SampleQuadCenter(off, 2, 3)) + 10);
        Assert.Equal(off.Rgba, Capture(lights.Select(l => l with { Enabled = false }).ToArray()).Rgba);
    }

    [Fact]
    public void StageOnlySky_KeepsEntireCharacterFrameIdenticalWithColoredAmbientAndLocalFill()
    {
        var frame = CreateQuadScene(
            [new("Enamel", MaterialSemanticRole.Metal, new(0.5f, 0.2f, 0.1f, 1f), Vector3.One, 24f),
             new("Ribbon", MaterialSemanticRole.Cloth, Vector4.One, Vector3.Zero, 8f),
             new("SceneBody", MaterialSemanticRole.Body, new(0.6f, 0.6f, 0.6f, 1f), Vector3.Zero, 8f)],
            Vector3.UnitZ, new(0.2f, 0.3f, 0.4f));
        var options = frame.Options! with { ModernV2 = new(ModernV2ToneMappingMode.GtUchimura) };
        var matFlags = frame.Materials.Select((m, idx) => idx == 2 ? m with { UseSceneLighting = true } : m).ToArray();
        var scene = new OriginalFrameScene(frame.Surface, options: options, materials: matFlags,
            lighting: new SceneLightingSnapshot([], settings: new SceneLightingSettings(EnvironmentStrength: 0.42f)));
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true, EnvironmentId: "stage-only", SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.05, 3.0, 0.1); }",
            Intensity: 3f, AmbientTint: new Vector3(0.1f, 1f, 0.1f), AllowCharacterDiffuseAmbient: false,
            RenderBackground: false, MaterialRoles: Enumerable.Repeat(D3D12SkyMaterialRole.Character, 3).ToArray());
        using var session = new D3D12FrameSession();
        var baseline = CaptureChecked(session, scene);
        var stageOnly = CaptureChecked(session, scene, skyEnvironment: sky);
        Assert.Equal(baseline.Rgba, stageOnly.Rgba);
    }

    [Fact]
    public void AutoCharacterLight_MultiLightMaxContributionZero_SuppressesSpecularAndRoomFill()
    {
        var stageId = Guid.NewGuid();
        var specs = new QuadMaterialSpec[]
        {
            new("Armor_Metal", MaterialSemanticRole.Metal, new(0.45f, 0.45f, 0.45f, 1f), Vector3.One, 32f),
            new("Dress_Cloth", MaterialSemanticRole.Cloth, new(0.45f, 0.45f, 0.45f, 1f), Vector3.Zero, 1f),
            new("Room_Stage", MaterialSemanticRole.Stage, new(0.60f, 0.60f, 0.60f, 1f), Vector3.Zero, 1f),
        };
        var towardPosZ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
        var autoCharLight = new NativeSceneLight(
            Guid.NewGuid(),
            "AutoKey",
            SceneLightKind.Directional,
            Vector3.Zero,
            towardPosZ,
            new(1.0f, 0.95f, 0.90f),
            Intensity: 2.5f,
            Receivers: new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [stageId]));

        OriginalFrameScene BuildScene(NativeSceneLight[]? lights)
        {
            var baseScene = CreateQuadScene(specs, Vector3.UnitY, lightAmbient: new(0.08f), nativeLights: lights);
            var flags = baseScene.Materials.Select(m => m.SemanticRole == MaterialSemanticRole.Stage
                ? m with { UseSceneLighting = true, PhysicalStage = true, LightReceiverObjectId = stageId }
                : m).ToArray();
            var opts = baseScene.Options! with
            {
                ModernV2 = baseScene.Options.ModernV2! with
                {
                    LightingFeedback = new(MultiLightMaxContribution: 0f),
                },
            };
            return new OriginalFrameScene(baseScene.Surface, options: opts, materials: flags, lighting: baseScene.Lighting);
        }

        using var session = new D3D12FrameSession();
        var withoutLight = CaptureChecked(session, BuildScene([autoCharLight with { Enabled = false }]));
        var withZeroBudgetAutoLight = CaptureChecked(session, BuildScene([autoCharLight]));

        var metalBaseline = SampleQuadCenter(withoutLight, 0, specs.Length);
        var metalZeroBudget = SampleQuadCenter(withZeroBudgetAutoLight, 0, specs.Length);
        var clothBaseline = SampleQuadCenter(withoutLight, 1, specs.Length);
        var clothZeroBudget = SampleQuadCenter(withZeroBudgetAutoLight, 1, specs.Length);

        Assert.Equal(metalBaseline, metalZeroBudget);
        Assert.Equal(clothBaseline, clothZeroBudget);
    }

    private static D3D12SkyEnvironmentDescriptor CreateRedBlueSky(float rotation) => new(
        Enabled: true,
        EnvironmentId: "dc-rotated-red-blue-sky",
        SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
        ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return dir.z < 0.0 ? float3(1.0, 0.08, 0.08) : float3(0.08, 0.08, 1.0); }",
        Intensity: 1.8f,
        RotationRadians: rotation,
        AllowCharacterDiffuseAmbient: true,
        RenderBackground: false,
        MaterialRoles: [D3D12SkyMaterialRole.Character]);

    [Fact]
    public void SkyPrefilterIbl_QuarterTurnMatchesBackgroundHandedness()
    {
        var frame = CreateQuadScene(
            [GrayQuad("Metal", MaterialSemanticRole.Metal)],
            Vector3.UnitZ, new(0.02f));
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true, EnvironmentId: "dc-sky-x-axis", SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 d) { return d.x > 0 ? float3(0.05, 1, 0.05) : float3(1, 0.05, 0.05); }",
            RotationRadians: MathF.PI / 2, AllowCharacterDiffuseAmbient: true, RenderBackground: true);
        using var session = new D3D12FrameSession();
        var image = CaptureChecked(session, frame, skyEnvironment: sky);
        var metal = SampleQuadCenter(image, 0, 1);
        int edge = (Height / 2 * Width + 4) * 4;
        // +Z background turns toward -X, while the reflected -Z turns toward +X.
        Assert.True(image.Rgba[edge] > image.Rgba[edge + 1] + 20);
        Assert.True(metal[1] > metal[0] + 20);
        TestContext.Current.TestOutputHelper?.WriteLine($"90deg reflection={string.Join(",", metal)} background={string.Join(",", image.Rgba[edge..(edge + 3)])}");
    }

    [Theory]
    [InlineData(MaterialSemanticRole.Metal)]
    [InlineData(MaterialSemanticRole.Body)]
    [InlineData(MaterialSemanticRole.Stage)]
    public void SkyTint_LinearRadianceMatchesEquivalentWhiteSky(MaterialSemanticRole role)
    {
        var frame = CreateQuadScene(
            [GrayQuad(role.ToString(), role)],
            Vector3.UnitZ, new(0.02f));
        using var session = new D3D12FrameSession();
        RenderedFrame Capture(float tint, float intensity) => CaptureChecked(session, frame,
            skyEnvironment: new(Enabled: true, EnvironmentId: "dc-sky-white",
                SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
                ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 d) { return float3(1, 1, 1); }",
                Intensity: intensity, AmbientTint: new Vector3(tint), AllowCharacterDiffuseAmbient: true));
        var tinted = Capture(0.5f, 1f);
        // IEC 61966-2-1 decoded midpoint of the sRGB curve.
        var reference = Capture(1f, 0.21404114f);
        TestContext.Current.TestOutputHelper?.WriteLine($"{role} tint={string.Join(",", SampleQuadCenter(tinted, 0, 1))} reference={string.Join(",", SampleQuadCenter(reference, 0, 1))}");
        Assert.Equal(reference.Rgba, tinted.Rgba);
    }

    [Fact]
    public void SkyPrefilterIbl_HalfTurnReversesRedBlueReflections()
    {
        var frame = CreateQuadScene(
            [new("Armor_Metal", MaterialSemanticRole.Metal, new(0.75f, 0.75f, 0.75f, 1f), Vector3.One, 48f)],
            lightDirection: Vector3.Normalize(new(0f, 0.25f, 0.97f)),
            lightAmbient: new(0.05f));

        using var session = new D3D12FrameSession();
        var rot0Img = CaptureChecked(session, frame, skyEnvironment: CreateRedBlueSky(0f));
        var rotPiImg = CaptureChecked(session, frame, skyEnvironment: CreateRedBlueSky(MathF.PI));

        var rot0Metal = SampleQuadCenter(rot0Img, 0, 1);
        var rotPiMetal = SampleQuadCenter(rotPiImg, 0, 1);
        TestContext.Current.TestOutputHelper?.WriteLine($"0deg={string.Join(",", rot0Metal)} 180deg={string.Join(",", rotPiMetal)}");
        Assert.True(rot0Metal[0] > rot0Metal[2] + 20, $"Expected red reflection before rotation: {string.Join(",", rot0Metal)}");
        Assert.True(rotPiMetal[2] > rotPiMetal[0] + 20, $"Expected blue reflection after 180deg rotation: {string.Join(",", rotPiMetal)}");
    }

    [Fact]
    public void LightingFeedbackZero_DisablesCharacterSpecularIblEvenWithSky()
    {
        var baseFrame = CreateQuadScene(
            [new("Armor_Metal", MaterialSemanticRole.Metal, new(0.72f, 0.72f, 0.72f, 1f), Vector3.One, 32f)],
            lightDirection: Vector3.Normalize(new(0f, 0.25f, 0.97f)),
            lightAmbient: new(0.05f));
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "dc-feedback-zero-sky",
            SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.08, 0.65, 1.0); }",
            Intensity: 2.0f,
            AllowCharacterDiffuseAmbient: true,
            RenderBackground: false,
            MaterialRoles: [D3D12SkyMaterialRole.Character]);

        var optsFeedbackOn = baseFrame.Options! with
        {
            ModernV2 = baseFrame.Options.ModernV2! with
            {
                LightingFeedback = new(ChromaticAmbientTintStrength: 0f) { CharacterSpecularIblStrength = 1f },
            },
        };
        var optsFeedbackOff = baseFrame.Options! with
        {
            ModernV2 = baseFrame.Options.ModernV2! with
            {
                LightingFeedback = new ViewModernV2Options(LightingFeedbackStrength: 0f).ToCoreOptions().EffectiveLightingFeedback,
            },
        };
        var optsExplicitIblZero = baseFrame.Options! with
        {
            ModernV2 = baseFrame.Options.ModernV2! with
            {
                LightingFeedback = new(ChromaticAmbientTintStrength: 0f) { CharacterSpecularIblStrength = 0f, SurfaceResponse = 0f },
            },
        };

        using var session = new D3D12FrameSession();
        var withIblOn = CaptureChecked(session, new OriginalFrameScene(baseFrame.Surface, options: optsFeedbackOn, materials: baseFrame.Materials), skyEnvironment: sky);
        var withFeedbackOff = CaptureChecked(session, new OriginalFrameScene(baseFrame.Surface, options: optsFeedbackOff, materials: baseFrame.Materials), skyEnvironment: sky);
        var withExplicitZero = CaptureChecked(session, new OriginalFrameScene(baseFrame.Surface, options: optsExplicitIblZero, materials: baseFrame.Materials), skyEnvironment: sky);

        var onMetal = SampleQuadCenter(withIblOn, 0, 1);
        var offMetal = SampleQuadCenter(withFeedbackOff, 0, 1);
        Assert.True(onMetal[2] > onMetal[0] + 20, $"Expected cyan sky reflection when IBL active: {string.Join(",", onMetal)}");
        Assert.True(offMetal[2] - offMetal[0] <= 6, $"Expected neutral palette without sky reflection when feedback=0: {string.Join(",", offMetal)}");
        Assert.Equal(withExplicitZero.Rgba, withFeedbackOff.Rgba);
    }

    [Fact]
    public void SharedMetalAtlas_PreservesRedEnamelUnderCyanSky()
    {
        var frame = CreateQuadScene(
            [new("Metal", MaterialSemanticRole.Metal, Vector4.One, Vector3.Zero, 12f)],
            Vector3.Normalize(new(0, 0.7f, -0.7f)), new(0.55f));
        var original = frame.Surface.Snapshot;
        var atlas = new SceneTexture("enamel-silver", 2, 1, [158, 12, 20, 255, 185, 185, 185, 255]);
        var mesh = new SceneSnapshot(original.Vertices.ToArray(), original.Indices.ToArray(),
            [original.Materials[0] with { DiffuseTexture = 0 }], [atlas], original.World, original.Camera, original.LightDirection);
        var scene = new OriginalFrameScene(new(mesh, frame.Surface.Materials, frame.Surface.Profile),
            options: frame.Options, materials: frame.Materials);
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true, EnvironmentId: "cyan-atlas", SourceKind: D3D12SkyEnvironmentSourceKind.Procedural,
            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.08, 0.65, 1.0); }",
            Intensity: 2f, AllowCharacterDiffuseAmbient: true, RenderBackground: false,
            MaterialRoles: [D3D12SkyMaterialRole.Character]);

        using var session = new D3D12FrameSession();
        var image = CaptureChecked(session, scene, skyEnvironment: sky);
        var enamel = SampleQuadCenter(image, 0, 2);
        var silver = SampleQuadCenter(image, 1, 2);
        Assert.True(enamel[0] > Math.Max(enamel[1], enamel[2]) + 60, string.Join(",", enamel));
        Assert.True(silver[2] > silver[0] + 15, string.Join(",", silver));
    }

    // The next submission resets the queue, so check each capture before another can start.
    private static RenderedFrame CaptureChecked(D3D12FrameSession session, OriginalFrameScene scene,
        D3D12SkyEnvironmentDescriptor? skyEnvironment = null)
    {
        AssertDebugLayerWhenRequested(session.Runtime);
        var frame = session.Capture(scene, Width, Height, skyEnvironment: skyEnvironment);
        Assert.Empty(session.LastDebugMessages);
        return frame;
    }

    private static void AssertDebugLayerWhenRequested(D3D12GpuRuntime runtime)
    {
        if (Environment.GetEnvironmentVariable("MMD_D3D12_DEBUG") == "1")
            Assert.True(runtime.DebugRequested && runtime.DebugLayerEnabled && runtime.DebugQueue is not null,
                $"MMD_D3D12_DEBUG=1 did not activate the layer/InfoQueue (layer={runtime.DebugLayerEnabled}, queue={runtime.DebugQueue is not null}).");
    }

    [Theory]
    [InlineData(FrameAntialiasing.Off, 1, 1)]
    [InlineData(FrameAntialiasing.Off, 1, 4)]
    [InlineData(FrameAntialiasing.Msaa2X, 2, 1)]
    [InlineData(FrameAntialiasing.Msaa4X, 4, 1)]
    public void ContactShadow_BehindFullyCoveredTransparentDrawDoesNotDarkenForeground(
        FrameAntialiasing antialiasing, int msaaSamples, int spatialSamples)
    {
        using var session = new D3D12FrameSession();
        var style = CreateContactStep();
        var options = ContactOptions() with { Antialiasing = antialiasing, SpatialSamples = spatialSamples };
        AssertContactCoverage(session, style, options);
        Assert.Equal(msaaSamples, session.Statistics!.MsaaSampleCount);
        Assert.Equal(spatialSamples, session.Statistics.SpatialSamples);
    }

    [Theory]
    [InlineData(FrameAntialiasing.Off)]
    [InlineData(FrameAntialiasing.Msaa4X)]
    public void ContactShadow_CrossingOitLayersHideTheReceiver(FrameAntialiasing antialiasing)
    {
        using var session = new D3D12FrameSession();
        var covered = AssertContactCoverage(session, CreateContactStep(crossing: true),
            ContactOptions() with { Antialiasing = antialiasing });
        Assert.Equal(OriginalFrameMath.MsaaSampleCount(antialiasing), session.Statistics!.MsaaSampleCount);
        // Blue crosses in front of the warm veil on the left and passes behind it on the right.
        // A single ordering for both quads cannot produce this reversal.
        Assert.True(covered[2] > covered[0] && covered[^4] > covered[^2]);
    }

    [Fact]
    public void ContactShadow_PtStyledSurfacesHideTheReceiver()
    {
        using var session = new D3D12FrameSession();
        var options = ContactOptions() with
        {
            PipelineMode = RenderPipelineMode.PathTracing,
            PathTracing = new(PathTracingShadingMode.PhysicalWithStyledCharacters, SamplesPerFrame: 1, MaxBounces: 1,
                ProgressiveAccumulation: false, Denoiser: RayGiDenoiser.Off, UseHardwareRayTracing: false),
        };
        AssertContactCoverage(session, CreateContactStep(), options);
        Assert.Contains(session.LastRecordings, record => record.Channel == "path-tracing:styled-surfaces");
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.55f)]
    public void ContactShadow_NonFacialReceiverIsIndependentOfSsaoWeight(float weight)
    {
        using var session = new D3D12FrameSession();
        var style = CreateContactStep();
        var options = ContactOptions();
        var reference = CaptureContactStripe(session, style, options, cover: false, contact: true);
        session.ModernV2PluginStyles = new RoleOverrideStyle(new(Overrides: new(SsaoMaskWeight: weight)));
        var off = CaptureContactStripe(session, style, options, cover: false, contact: false);
        var on = CaptureContactStripe(session, style, options, cover: false, contact: true);
        AssertVisibleContactShadow(off, on);
        TestContext.Current.TestOutputHelper?.WriteLine($"aoWeight={weight} peakR={PeakContactDarkening(off, on)}");
        Assert.Equal(reference, on);
    }

    [Theory]
    [InlineData(false, FrameAntialiasing.Off)]
    [InlineData(true, FrameAntialiasing.Off)]
    [InlineData(false, FrameAntialiasing.Msaa4X)]
    [InlineData(true, FrameAntialiasing.Msaa4X)]
    public void ContactShadow_BlackReceiverCannotDarkenHalfTransparentForeground(bool crossing, FrameAntialiasing antialiasing)
    {
        var black = new ModernV2PluginSurfaceShaderSpec("test.contact.black", """
            #include "ModernV2/SurfaceContract.hlsli"
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                o.ColorLinear = float3(0.0, 0.0, 0.0);
                return o;
            }
            """);
        using var session = new D3D12FrameSession();
        var style = CreateContactStep(alpha: 0.5f, crossing: crossing);
        var options = ContactOptions() with { Antialiasing = antialiasing };
        // A colored receiver must still show its shadow through partial coverage.
        var coloredOff = CaptureContactStripe(session, style, options, cover: true, contact: false);
        var coloredOn = CaptureContactStripe(session, style, options, cover: true, contact: true);
        Assert.True(PeakContactDarkening(coloredOff, coloredOn) > 0);

        session.ModernV2PluginStyles = new RoleOverrideStyle(new(SurfaceShader: black));
        var receiver = CaptureContactStripe(session, style, options, cover: false, contact: false);
        var off = CaptureContactStripe(session, style, options, cover: true, contact: false);
        var on = CaptureContactStripe(session, style, options, cover: true, contact: true);
        Assert.Equal(OriginalFrameMath.MsaaSampleCount(antialiasing), session.Statistics!.MsaaSampleCount);
        for (int i = 0; i < receiver.Length; i += 4)
        {
            Assert.Equal(0, receiver[i] + receiver[i + 1] + receiver[i + 2]);
            Assert.True(off[i] + off[i + 1] + off[i + 2] > 0);
        }
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"crossing={crossing} {antialiasing} half alpha peakR colored={PeakContactDarkening(coloredOff, coloredOn)} black={PeakContactDarkening(off, on)}");
        // Multiplying a black receiver by any shadow factor leaves its contribution exactly zero.
        Assert.Equal(off, on);
    }

    private sealed class RoleOverrideStyle(ModernV2PluginMaterialDrawData receiver, MaterialSemanticRole role = MaterialSemanticRole.Stage) : IModernV2PluginStyleProvider
    {
        public ModernV2PluginMaterialDrawData? ResolveMaterial(int materialIndex, MaterialSemanticRole defaultRole)
            => defaultRole == role ? receiver : null;
    }

    private static OriginalFrameOptions ContactOptions() => new(OriginalAlphaBlendMode.Normal, true, true,
        PipelineMode: RenderPipelineMode.ModernV2)
    {
        ModernV2 = new(ModernV2ToneMappingMode.GtUchimura,
            Shadow: new(EnableSceneCsm: false, EnablePerCharacterShadow: false,
                EnableContactShadow: false, ContactShadowStrength: 0.9f, ContactShadowLength: 0.65f),
            Features: new(EnableSemanticMaskedDepthRim: false, EnableExplicitReactiveMask: false))
    };

    private static byte[] AssertContactCoverage(D3D12FrameSession session, OriginalStyleScene style, OriginalFrameOptions options)
    {
        var bareOff = CaptureContactStripe(session, style, options, cover: false, contact: false);
        var bareOn = CaptureContactStripe(session, style, options, cover: false, contact: true);
        AssertVisibleContactShadow(bareOff, bareOn);
        var coveredOff = CaptureContactStripe(session, style, options, cover: true, contact: false);
        var coveredOn = CaptureContactStripe(session, style, options, cover: true, contact: true);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{options.PipelineMode} {options.Antialiasing} spatial={options.SpatialSamples} peakR bare={PeakContactDarkening(bareOff, bareOn)} covered={PeakContactDarkening(coveredOff, coveredOn)}");
        Assert.NotEqual(bareOff, coveredOff);
        Assert.Equal(coveredOff, coveredOn);
        return coveredOn;
    }

    private static void AssertVisibleContactShadow(byte[] off, byte[] on)
    {
        int peak = PeakContactDarkening(off, on);
        Assert.True(peak > 8, $"The visible stage must receive a contact shadow (peak red drop={peak}).");
    }

    private static int PeakContactDarkening(byte[] off, byte[] on)
    {
        // Only the left half through the center pixel is on the receiving side of the depth step.
        int peak = 0;
        for (int i = 0; i < off.Length / 2; i += 4)
            peak = Math.Max(peak, off[i] - on[i]);
        return peak;
    }

    private static byte[] CaptureContactStripe(D3D12FrameSession session, OriginalStyleScene style,
        OriginalFrameOptions options, bool cover, bool contact)
    {
        var v2 = options.ModernV2!;
        var flags = style.Materials.Select((_, i) => new OriginalFrameMaterialFlags(false, false, false,
            SurfaceEnabled: i == 0 || cover) { SemanticRole = i == 0 ? MaterialSemanticRole.Stage : MaterialSemanticRole.Translucent }).ToArray();
        var scene = new OriginalFrameScene(style, options: options with
        {
            ModernV2 = v2 with { Shadow = v2.EffectiveShadow with { EnableContactShadow = contact } }
        }, materials: flags);
        var frame = CaptureChecked(session, scene);
        if (options.PipelineMode == RenderPipelineMode.ModernV2)
            Assert.Equal(contact, session.ModernV2Statistics!.ContactShadowActive);
        const int radius = 12;
        return frame.Rgba.AsSpan((Height / 2 * Width + Width / 2 - radius) * 4, (radius * 2 + 1) * 4).ToArray();
    }

    private static OriginalStyleScene CreateContactStep(float alpha = 1f, bool crossing = false)
    {
        // A shallow depth step produces a contact stripe on the rear receiver.
        var vertices = new List<SceneVertex>();
        var indices = new List<uint>();
        void Quad(float left, float right, float leftZ, float rightZ)
        {
            uint start = (uint)vertices.Count;
            vertices.Add(new(new(left, -1, leftZ), -Vector3.UnitZ, new(0, 1)));
            vertices.Add(new(new(right, -1, rightZ), -Vector3.UnitZ, new(1, 1)));
            vertices.Add(new(new(right, 1, rightZ), -Vector3.UnitZ, new(1, 0)));
            vertices.Add(new(new(left, 1, leftZ), -Vector3.UnitZ, new(0, 0)));
            indices.AddRange([start, start + 2, start + 1, start, start + 3, start + 2]);
        }
        Quad(-2, 2, 0, 0);
        Quad(0, 2, -0.08f, -0.08f);
        Quad(-1, 1, -1, -1);
        var materials = new List<SceneMaterial>
        {
            new("Step", 0, 12, new(0.65f, 0.6f, 0.55f, 1), Vector3.Zero, Vector3.Zero, 1),
            new("Veil", 12, 6, new(0.8f, 0.6f, 0.5f, alpha), Vector3.Zero, Vector3.Zero, 1),
        };
        if (crossing)
        {
            Quad(-1, 1, -1.4f, -0.6f);
            materials.Add(new("Crossing", 18, 6, new(0.05f, 0.2f, 1f, 0.65f), Vector3.Zero, Vector3.Zero, 1));
        }
        var mesh = new SceneSnapshot(vertices.ToArray(), indices.ToArray(), materials.ToArray(),
            camera: new(new(0, 0, -6), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 40, LeftHanded: true),
            lightDirection: Vector3.Normalize(new(1, 0, -0.25f)));
        return new OriginalStyleScene(mesh, materials.Select(_ => new OriginalStyleMaterialBinding(Vector3.One)));
    }

    private readonly record struct QuadMaterialSpec(
        string Name,
        MaterialSemanticRole Role,
        Vector4 Diffuse,
        Vector3 Specular,
        float Shininess);

    private static OriginalFrameScene CreateQuadScene(
        IReadOnlyList<QuadMaterialSpec> specs,
        Vector3 lightDirection,
        Vector3 lightAmbient,
        Vector3? lightSpecular = null,
        Vector3? normal = null,
        float charSpecularIblStrength = 1.0f,
        NativeSceneLight[]? nativeLights = null)
    {
        var n = Vector3.Normalize(normal ?? -Vector3.UnitZ);
        int count = specs.Count;
        float totalSpan = 4.8f;
        float slotWidth = totalSpan / count;
        float quadHalfWidth = slotWidth * 0.38f;
        float quadHalfHeight = 0.85f;

        var vertices = new SceneVertex[count * 4];
        var indices = new uint[count * 6];
        var materials = new SceneMaterial[count];
        var bindings = new OriginalStyleMaterialBinding[count];
        var flags = new OriginalFrameMaterialFlags[count];

        for (int i = 0; i < count; i++)
        {
            float cx = -totalSpan * 0.5f + slotWidth * (i + 0.5f);
            int vBase = i * 4;
            vertices[vBase + 0] = new(new(cx - quadHalfWidth, -quadHalfHeight, 0f), n, new(0f, 1f));
            vertices[vBase + 1] = new(new(cx + quadHalfWidth, -quadHalfHeight, 0f), n, new(1f, 1f));
            vertices[vBase + 2] = new(new(cx + quadHalfWidth, quadHalfHeight, 0f), n, new(1f, 0f));
            vertices[vBase + 3] = new(new(cx - quadHalfWidth, quadHalfHeight, 0f), n, new(0f, 0f));

            int iBase = i * 6;
            indices[iBase + 0] = (uint)(vBase + 0);
            indices[iBase + 1] = (uint)(vBase + 2);
            indices[iBase + 2] = (uint)(vBase + 1);
            indices[iBase + 3] = (uint)(vBase + 0);
            indices[iBase + 4] = (uint)(vBase + 3);
            indices[iBase + 5] = (uint)(vBase + 2);

            var spec = specs[i];
            materials[i] = new SceneMaterial(
                spec.Name,
                iBase,
                6,
                spec.Diffuse,
                spec.Specular,
                Vector3.Zero,
                spec.Shininess);
            bindings[i] = new OriginalStyleMaterialBinding(Vector3.One, DoubleSided: true);
            flags[i] = new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = spec.Role };
        }

        var camera = new SceneCamera(
            new(0f, 0f, -6f),
            Vector3.Zero,
            Vector3.UnitY,
            5f,
            0.1f,
            40f,
            VerticalFovDegrees: 45f,
            LeftHanded: true);
        var snapshot = new SceneSnapshot(vertices, indices, materials, [], Matrix4x4.Identity, camera, lightDirection);
        var profile = new OriginalStyleProfile(lightAmbient, lightSpecular ?? Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp);
        var v2Opts = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            Shadow: new ModernV2ShadowOptions(
                EnablePerCharacterShadow: false,
                EnableSceneCsm: false,
                EnableHairOnFaceShadow: false,
                EnableSphereNormalFace: false,
                EnableContactShadow: false),
            LightingFeedback: new() { CharacterSpecularIblStrength = charSpecularIblStrength },
            Features: new ModernV2FeatureOptions(EnableSemanticMaskedDepthRim: false));
        var options = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal,
            true,
            false,
            BackgroundColor: Vector4.Zero,
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = v2Opts,
        };
        var lighting = nativeLights is { Length: > 0 }
            ? new SceneLightingSnapshot(nativeLights, settings: new SceneLightingSettings(EnvironmentStrength: 0.03f))
            : null;
        return new OriginalFrameScene(
            new OriginalStyleScene(snapshot, bindings, profile),
            null,
            null,
            options,
            flags,
            lighting);
    }

    private static byte[] SampleQuadCenter(RenderedFrame frame, int quadIndex, int quadCount)
    {
        // Match CreateQuadScene layout: totalSpan = 4.8, camera at z=-6, VerticalFovDegrees=45, LeftHanded=true.
        const float totalSpan = 4.8f;
        float slotWidth = totalSpan / quadCount;
        float cx = -totalSpan * 0.5f + slotWidth * (quadIndex + 0.5f);
        float halfHeight = 6f * MathF.Tan(45f * MathF.PI / 360f);
        float halfWidth = halfHeight * (Width / (float)Height);
        int px = Math.Clamp((int)MathF.Round((0.5f + cx / (2f * halfWidth)) * Width), 0, Width - 1);
        int py = Height / 2;
        int offset = (py * Width + px) * 4;
        var rgba = frame.Rgba.AsSpan(offset, 4).ToArray();
        Assert.Equal(255, rgba[3]);
        return rgba;
    }

    private static double Luma(byte[] rgba) => 0.2126 * rgba[0] + 0.7152 * rgba[1] + 0.0722 * rgba[2];

    private static double LumaDelta(byte[] before, byte[] after) => Luma(after) - Luma(before);
}
