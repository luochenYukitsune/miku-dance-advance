using System.Numerics;
using System.Runtime.InteropServices;
using Mmd.Modern.Core;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput.D3D12;
using Xunit;

using SceneSnapshot = Mmd.Modern.Core.SceneSnapshot;

namespace Mmd.Modern.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12StarRailLightmapRampTests
{
    private const int Width = 129, Height = 97;

    [Fact]
    public void FaceSdfAlphaEncodingIsValidatedAndEncodedDistinctlyFromGrayRed()
    {
        var grayRed = T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.StarRailStyleId, 0, encoding: "GrayRed");
        var alpha = T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.StarRailStyleId, 0, encoding: "Alpha");
        var invalid = T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.StarRailStyleId, 0, encoding: "Green");

        Assert.True(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, grayRed, D3D12CharacterMaterialRole.Face, 1).IsValid);
        Assert.True(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, alpha, D3D12CharacterMaterialRole.Face, 1).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, invalid, D3D12CharacterMaterialRole.Face, 1).IsValid);

        var grayDraw = T8cTestHelpers.BuildPluginDraw(T8cTestHelpers.StarRailStyleId, grayRed, D3D12CharacterMaterialRole.Face)!;
        var alphaDraw = T8cTestHelpers.BuildPluginDraw(T8cTestHelpers.StarRailStyleId, alpha, D3D12CharacterMaterialRole.Face)!;

        var grayFloats = MemoryMarshal.Cast<byte, float>(grayDraw.ConstantBufferData.Span);
        var alphaFloats = MemoryMarshal.Cast<byte, float>(alphaDraw.ConstantBufferData.Span);
        Assert.Equal(0f, grayFloats[10]);
        Assert.Equal(1f, alphaFloats[10]);

        var grayMap = T8cTestHelpers.CreateSingleBindingMap(T8cTestHelpers.StarRailStyleId, grayRed, D3D12CharacterMaterialRole.Face);
        var alphaMap = T8cTestHelpers.CreateSingleBindingMap(T8cTestHelpers.StarRailStyleId, alpha, D3D12CharacterMaterialRole.Face);
        Assert.False(D3D12SurfaceStyleMap.Equivalent(grayMap, alphaMap));
    }

    [Fact]
    public void LightmapRampModeDescriptorAndValidationContracts()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.StarRailStyleId);
        var mode = Assert.Single(style.MaterialModes, m => m.ModeId == "lightmap-ramp");
        Assert.True(mode.ReplacesOrdinaryPmxTreatment);
        Assert.Equal([StyleMaterialRole.Body, StyleMaterialRole.Hair], mode.AllowedRoles);
        Assert.Equal(["lightmap", "warmRamp", "coolRamp"], mode.TextureInputs.Select(t => t.SlotKey).ToArray());

        var valid = RampBinding(0, 1, coolRamp: 2);
        Assert.True(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, valid, D3D12CharacterMaterialRole.Body, 3).IsValid);
        Assert.True(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, valid, D3D12CharacterMaterialRole.Hair, 3).IsValid);
        Assert.True(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, coolRamp: -1), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, valid, D3D12CharacterMaterialRole.Face, 3).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, valid, D3D12CharacterMaterialRole.Eye, 3).IsValid);

        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(-1, 1), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, -1), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, coolRamp: 2), D3D12CharacterMaterialRole.Body, 2).IsValid);

        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, rampEncoding: "Bgr"), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, shadowChannel: "Blue"), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, specularChannel: "Red"), D3D12CharacterMaterialRole.Body, 2).IsValid);

        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, stripCount: 0), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, stripCount: 17), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, stripCount: 4.5), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, rampMix: float.NaN), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, rampMix: 1.1f), D3D12CharacterMaterialRole.Body, 2).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, specularPower: 0.5f), D3D12CharacterMaterialRole.Body, 2).IsValid);

        var combinedHair = style.ValidateMaterial(new StyleMaterialValidationContext(
            Guid.Empty, 0, null, StyleMaterialRole.Hair,
            [valid, T8cTestHelpers.StarMcHairBinding(T8cTestHelpers.StarRailStyleId, 0, 1)], 3));
        Assert.False(combinedHair.IsValid);
    }

    [Fact]
    public void LightmapRampShaderCompilesAcrossAllSurfaceVariants()
    {
        var shader = T8cTestHelpers.CompilePluginV2Surface(T8cTestHelpers.StarRailStyleId, "lightmap-ramp");
        Assert.Equal([(byte)'D', (byte)'X', (byte)'B', (byte)'C'], shader[..4]);

        var source = T8cTestHelpers.GetPluginV2SurfaceSource(T8cTestHelpers.StarRailStyleId, "lightmap-ramp");
        Assert.Contains("MdaV2EvaluateSurface", source);
        Assert.Contains("StarRailV2SamplePluginLevel", source);
    }

    [Fact]
    public void ProfileJsonV14RoundTripsLightmapRampAndFaceSdfAlpha()
    {
        var profile = new D3D12MaterialBindingProfile(
            stableId: "star-rail-ramp-roundtrip",
            name: "Star Rail Ramp Profile",
            layoutFingerprint: new string('a', 64),
            materials:
            [
                new(0, D3D12CharacterMaterialRole.Face, pluginBindings: [T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.StarRailStyleId, 0, encoding: "Alpha")]),
                new(1, D3D12CharacterMaterialRole.Body, pluginBindings: [RampBinding(0, 1, coolRamp: 2, stripCount: 8, rampMix: 0.35f, rampEncoding: "LinearRgb", shadowChannel: "Red", specularChannel: "Alpha")]),
                new(2, D3D12CharacterMaterialRole.Hair, pluginBindings: [RampBinding(0, 1)]),
            ],
            pipelineId: T8cTestHelpers.StarRailStyleId);

        byte[] json = D3D12MaterialBindingProfileJson.Encode(profile);
        var decoded = D3D12MaterialBindingProfileJson.Decode(json, "star-rail-ramp-roundtrip");
        Assert.Equal(profile.StableId, decoded.StableId);
        Assert.Equal(profile.Name, decoded.Name);
        Assert.Equal(profile.PipelineId, decoded.PipelineId);
        Assert.Equal(profile.Materials, decoded.Materials);
    }

    [Fact, Trait("Category", "Gpu")]
    public void FaceSdfAlphaReadsAlphaChannelIndependentlyFromRedChannel()
    {
        using var session = new D3D12FrameSession();
        byte[] texBytes =
        [
            0, 0, 0, 0,
            30, 0, 0, 200,
            200, 0, 0, 30,
            255, 0, 0, 255,
        ];
        var faceScene = FaceChannelFixture(texBytes);

        var grayLeft = session.Capture(faceScene, Width, Height, surfaceStyles: FaceMap(T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.StarRailStyleId, 0, encoding: "GrayRed")));
        var alphaLeft = session.Capture(faceScene, Width, Height, surfaceStyles: FaceMap(T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.StarRailStyleId, 0, encoding: "Alpha")));

        static float SrgbToLinear(float s) => s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        static float LinearToSrgb(float l) => l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
        static Vector4 SrgbVec(Vector3 lin) => new(LinearToSrgb(lin.X), LinearToSrgb(lin.Y), LinearToSrgb(lin.Z), 1f);
        Vector3 albedoLin = new(SrgbToLinear(0.6f), SrgbToLinear(0.4f), SrgbToLinear(0.2f));
        Vector4 litExpected = SrgbVec(albedoLin * 1.05f);
        Vector4 shadowExpected = SrgbVec(albedoLin * SrgbToLinear(0.2f) * 0.92f);

        // UV -0.375 -> 0.625 samples pixel 2 (R=200 lit, A=30 dark).
        D3D12OriginalFrameTests.AssertPixel(grayLeft, Width / 2, Height / 3, litExpected);
        D3D12OriginalFrameTests.AssertPixel(alphaLeft, Width / 2, Height / 3, shadowExpected);

        // Reversing right basis flips UV to 0.375 (pixel 1: R=30 dark, A=200 lit).
        var grayRight = session.Capture(faceScene, Width, Height, surfaceStyles: FaceMap(T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.StarRailStyleId, 0, right: -Vector3.UnitX, encoding: "GrayRed")));
        var alphaRight = session.Capture(faceScene, Width, Height, surfaceStyles: FaceMap(T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.StarRailStyleId, 0, right: -Vector3.UnitX, encoding: "Alpha")));
        D3D12OriginalFrameTests.AssertPixel(grayRight, Width / 2, Height / 3, shadowExpected);
        D3D12OriginalFrameTests.AssertPixel(alphaRight, Width / 2, Height / 3, litExpected);
    }

    [Fact, Trait("Category", "Gpu")]
    public void LightmapRampPartitionsRowsByAlphaBlendsCoolWarmAndAppliesSpecular()
    {
        using var session = new D3D12FrameSession();
        var warmRamp = MakeRampTexture(
            row0Dark: (40, 10, 10), row0Lit: (220, 40, 40),
            row4Dark: (10, 20, 50), row4Lit: (40, 80, 230));
        var coolRamp = MakeRampTexture(
            row0Dark: (10, 40, 15), row0Lit: (40, 220, 60),
            row4Dark: (40, 15, 45), row4Lit: (180, 50, 220));

        static byte LinearRampToSrgbByte(byte b, float scale = 1.05f)
        {
            float l = (b / 255f) * scale;
            float s = l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
            return (byte)Math.Clamp(MathF.Round(s * 255f), 0f, 255f);
        }
        static byte SrgbRampToSrgbByte(byte b, float scale = 1.05f)
        {
            float s0 = b / 255f;
            float l = (s0 <= 0.04045f ? s0 / 12.92f : MathF.Pow((s0 + 0.055f) / 1.055f, 2.4f)) * scale;
            float s = l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(MathF.Max(l, 0f), 1f / 2.4f) - 0.055f;
            return (byte)Math.Clamp(MathF.Round(s * 255f), 0f, 255f);
        }

        // 1) Row 0 warm lit, no cool ramp, no specular -> warm red (220, 40, 40) scaled by 1.05f in linear -> sRGB.
        var lmRow0 = new SceneTexture("lm-row0", 1, 1, [255, 255, 0, 0]);
        var baselineMmd = session.Capture(RampScene(lmRow0, warmRamp, coolRamp), Width, Height);
        var warmRow0 = session.Capture(
            RampScene(lmRow0, warmRamp, coolRamp),
            Width,
            Height,
            surfaceStyles: RampMap(RampBinding(0, 1, coolRamp: -1, rampEncoding: "LinearRgb", specularStrength: 0f)));
        AssertNearPixel(warmRow0, Width / 2, Height / 3, LinearRampToSrgbByte(220), LinearRampToSrgbByte(40), LinearRampToSrgbByte(40));

        // Adjacent MMD material stays bit-exact.
        Assert.Equal(
            Pixel(baselineMmd, Width / 2, Height * 2 / 3),
            Pixel(warmRow0, Width / 2, Height * 2 / 3));

        // 2) Row 4 (alpha=133 -> floor(0.5215 * 8) = 4) -> warm blue (40, 80, 230).
        var lmRow4 = new SceneTexture("lm-row4", 1, 1, [255, 255, 0, 133]);
        var warmRow4 = session.Capture(
            RampScene(lmRow4, warmRamp, coolRamp),
            Width,
            Height,
            surfaceStyles: RampMap(RampBinding(0, 1, coolRamp: -1, rampEncoding: "LinearRgb", specularStrength: 0f)));
        AssertNearPixel(warmRow4, Width / 2, Height / 3, LinearRampToSrgbByte(40), LinearRampToSrgbByte(80), LinearRampToSrgbByte(230));

        // 3) Cool/warm ramp blending (rampMix=0 -> cool green (40, 220, 60)).
        var coolRow0 = session.Capture(
            RampScene(lmRow0, warmRamp, coolRamp),
            Width,
            Height,
            surfaceStyles: RampMap(RampBinding(0, 1, coolRamp: 2, rampMix: 0f, rampEncoding: "LinearRgb", specularStrength: 0f)));
        AssertNearPixel(coolRow0, Width / 2, Height / 3, LinearRampToSrgbByte(40), LinearRampToSrgbByte(220), LinearRampToSrgbByte(60));

        // 4) shadowChannel Green vs Red: R=255, G=0 -> Green puts rampU in dark half (40, 10, 10) * 0.92; Red puts rampU in lit half (220, 40, 40) * 1.05.
        var lmRedOnly = new SceneTexture("lm-red-only", 1, 1, [255, 0, 0, 0]);
        var shadowGreen = session.Capture(
            RampScene(lmRedOnly, warmRamp, coolRamp),
            Width,
            Height,
            surfaceStyles: RampMap(RampBinding(0, 1, shadowSoftness: 0f, rampEncoding: "LinearRgb", shadowChannel: "Green", specularStrength: 0f)));
        var shadowRed = session.Capture(
            RampScene(lmRedOnly, warmRamp, coolRamp),
            Width,
            Height,
            surfaceStyles: RampMap(RampBinding(0, 1, shadowSoftness: 0f, rampEncoding: "LinearRgb", shadowChannel: "Red", specularStrength: 0f)));
        AssertNearPixel(shadowGreen, Width / 2, Height / 3, LinearRampToSrgbByte(40, 0.92f), LinearRampToSrgbByte(10, 0.92f), LinearRampToSrgbByte(10, 0.92f));
        AssertNearPixel(shadowRed, Width / 2, Height / 3, LinearRampToSrgbByte(220), LinearRampToSrgbByte(40), LinearRampToSrgbByte(40));

        // 5) Specular mask channel: B=255, A=0 -> Blue lifts brightness; Alpha stays unlit.
        var lmBlueSpec = new SceneTexture("lm-blue-spec", 1, 1, [255, 255, 255, 0]);
        var specBlue = session.Capture(
            RampScene(lmBlueSpec, warmRamp, coolRamp),
            Width,
            Height,
            surfaceStyles: RampMap(RampBinding(0, 1, rampEncoding: "LinearRgb", specularStrength: 0.6f, specularChannel: "Blue")));
        var specAlphaOff = session.Capture(
            RampScene(lmBlueSpec, warmRamp, coolRamp),
            Width,
            Height,
            surfaceStyles: RampMap(RampBinding(0, 1, rampEncoding: "LinearRgb", specularStrength: 0.6f, specularChannel: "Alpha")));
        var pWarm = Pixel(warmRow0, Width / 2, Height / 3);
        var pSpecBlue = Pixel(specBlue, Width / 2, Height / 3);
        var pSpecAlphaOff = Pixel(specAlphaOff, Width / 2, Height / 3);
        Assert.Equal(pWarm, pSpecAlphaOff);
        Assert.True(pSpecBlue[1] > pWarm[1] + 100);

        // 6) rampEncoding Srgb vs LinearRgb: mid-gray (128) decodes to ~0.216 linear before 1.05x & sRGB OETF vs 0.502 linear -> ~191 sRGB.
        var grayRamp = MakeRampTexture(
            row0Dark: (128, 128, 128), row0Lit: (128, 128, 128),
            row4Dark: (128, 128, 128), row4Lit: (128, 128, 128));
        var linearMid = session.Capture(
            RampScene(lmRow0, grayRamp, coolRamp),
            Width,
            Height,
            surfaceStyles: RampMap(RampBinding(0, 1, coolRamp: -1, rampEncoding: "LinearRgb", specularStrength: 0f)));
        var srgbMid = session.Capture(
            RampScene(lmRow0, grayRamp, coolRamp),
            Width,
            Height,
            surfaceStyles: RampMap(RampBinding(0, 1, coolRamp: -1, rampEncoding: "Srgb", specularStrength: 0f)));
        var pLinearMid = Pixel(linearMid, Width / 2, Height / 3);
        var pSrgbMid = Pixel(srgbMid, Width / 2, Height / 3);
        byte linByte = LinearRampToSrgbByte(128);
        byte srgbByte = SrgbRampToSrgbByte(128);
        AssertNearPixel(linearMid, Width / 2, Height / 3, linByte, linByte, linByte);
        AssertNearPixel(srgbMid, Width / 2, Height / 3, srgbByte, srgbByte, srgbByte, tolerance: 3);
        Assert.True(pLinearMid[0] > pSrgbMid[0] + 60);
    }

    [Fact]
    public void StyleGlobalParametersOverrideDefaultStylizedShadingValues()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.StarRailStyleId);
        var globals = new StyleMaterialBindingData(
            StyleId: T8cTestHelpers.StarRailStyleId,
            ModeId: "default",
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["brightness"] = 1.45,
                ["shadowValue"] = 0.42,
                ["warmStrength"] = 0.15,
            });
        var context = new StyleDrawContext(
            ObjectId: Guid.Empty,
            MaterialIndex: 0,
            MaterialName: "clothes",
            ResolvedRole: StyleMaterialRole.Body,
            Bindings: [],
            BaseDiffuseColor: Vector4.One,
            BaseSpecularColor: Vector3.Zero,
            BaseSpecularPower: 1f,
            BaseAmbientColor: Vector3.Zero,
            BaseTextureIndex: -1,
            SphereTextureIndex: -1,
            SphereMode: 0,
            ToonTextureIndex: -1,
            SubTextureIndex: -1,
            IsTransparent: false,
            PrimaryLightDirection: -Vector3.UnitZ,
            PrimaryLightColor: Vector3.One,
            CameraPosition: new Vector3(0f, 0f, -5f),
            StylizedShading: null,
            Treatment: null,
            FaceEyeDefaults: style.DefaultFaceEye,
            StyleGlobalParameters: globals);

        var draw = style.BuildMaterialDrawData(context);
        Assert.NotNull(draw);
        Assert.Equal("default", draw!.ShaderModuleId);
        Assert.NotNull(draw.StylizedShadingOverride);
        Assert.Equal(1.45f, draw.StylizedShadingOverride!.Brightness, 4);
        Assert.Equal(0.42f, draw.StylizedShadingOverride.ShadowValue, 4);
        Assert.Equal(0.15f, draw.StylizedShadingOverride.WarmStrength, 4);
        Assert.Equal(style.DefaultStylizedShading!.Saturation, draw.StylizedShadingOverride.Saturation, 4);
    }

    [Fact, Trait("Category", "Gpu")]
    public void OpposingBacklightViewLightSumZeroDoesNotProduceNaN()
    {
        using var session = new D3D12FrameSession();
        var vertices = new SceneVertex[]
        {
            new(new(-0.8f, -0.5f, 0), Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, -0.5f, 0), Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, 0.5f, 0), Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(-0.8f, 0.5f, 0), Vector3.UnitZ, new(0.5f, 0.5f)),
        };

        // Case A: default PMX with additive sphere and opposing backlight (view = -Z, light = +Z -> l + view == 0).
        var defaultShading = D3D12StylePluginAdapter.ToD3D12StylizedShading(
            TestStylePlugins.GetStyle(T8cTestHelpers.StarRailStyleId).DefaultStylizedShading);
        var bodyStyle = new D3D12CharacterMaterialStyle(D3D12CharacterMaterialRole.Body, StylizedShading: defaultShading);
        var sphereTex = new SceneTexture("sphere-back", 1, 1, [200, 180, 160, 255]);
        var defSnapshot = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2],
            [new("backlit-metal", 0, 6, new(0.5f, 0.5f, 0.6f, 1f), Vector3.Zero, Vector3.Zero, 1)],
            [sphereTex],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
            lightDirection: Vector3.UnitZ);
        var defFrame = new OriginalFrameScene(
            new(defSnapshot, [new(new(0.8f, 0.8f, 0.9f), 0, OriginalSphereMode.Add, true)],
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
        var defOut = session.Capture(
            defFrame,
            Width,
            Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.StarRailStyleId], [bodyStyle]));
        var pDef = Pixel(defOut, Width / 2, Height / 2);
        Assert.Equal(255, pDef[3]);
        Assert.InRange(pDef[0], 30, 254);

        // Case B: lightmap-ramp with opposing backlight (l + alignedView == 0).
        var lm = new SceneTexture("lm-back", 1, 1, [255, 255, 255, 0]);
        var warmRamp = MakeRampTexture((60, 50, 70), (200, 180, 170), (40, 40, 60), (190, 190, 210));
        var rampSnapshot = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2],
            [new("ramp-backlit", 0, 6, new(0.7f, 0.7f, 0.7f, 1f), Vector3.Zero, Vector3.Zero, 1)],
            [lm, warmRamp],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
            lightDirection: Vector3.UnitZ);
        var rampFrame = new OriginalFrameScene(
            new(rampSnapshot, [new(Vector3.One, DoubleSided: true)],
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
        var rampOut = session.Capture(
            rampFrame,
            Width,
            Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap(
                [T8cTestHelpers.StarRailStyleId],
                [T8cTestHelpers.MaterialWithBinding(T8cTestHelpers.StarRailStyleId, RampBinding(0, 1, rampEncoding: "LinearRgb", specularStrength: 0.8f), D3D12CharacterMaterialRole.Body)]));
        var pRamp = Pixel(rampOut, Width / 2, Height / 2);
        Assert.Equal(255, pRamp[3]);
        Assert.InRange(pRamp[0], 40, 255);
    }

    [Fact, Trait("Category", "Gpu")]
    public void DefaultPmxModeAppliesToonShadowHueLitGatedSphereAndBackfaceDarkening()
    {
        using var session = new D3D12FrameSession();
        var defaultShading = D3D12StylePluginAdapter.ToD3D12StylizedShading(
            TestStylePlugins.GetStyle(T8cTestHelpers.StarRailStyleId).DefaultStylizedShading);
        var bodyStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Body,
            StylizedShading: defaultShading);

        // 1) Shadow hue shift from PMX ToonShadowColor (warm peach vs cool lavender in shadow).
        OriginalFrameScene MakeShadowHueScene(Vector3 toonShadow)
        {
            var normal = Vector3.Normalize(new Vector3(0.4f, 0f, 0.9f)); // facing away from -Z light -> shadowed
            var vertices = new SceneVertex[]
            {
                new(new(-0.8f, -0.5f, 0), normal, new(0.5f, 0.5f)),
                new(new(0.8f, -0.5f, 0), normal, new(0.5f, 0.5f)),
                new(new(0.8f, 0.5f, 0), normal, new(0.5f, 0.5f)),
                new(new(-0.8f, 0.5f, 0), normal, new(0.5f, 0.5f)),
            };
            var scene = new SceneSnapshot(
                vertices,
                [0, 2, 1, 0, 3, 2],
                [new("toon-hue", 0, 6, new(0.8f, 0.8f, 0.8f, 1f), Vector3.Zero, Vector3.Zero, 1)],
                camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
                lightDirection: -Vector3.UnitZ);
            return new(
                new(scene, [new(toonShadow, DoubleSided: true)], new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
        }

        var warmShadow = session.Capture(
            MakeShadowHueScene(new(0.97f, 0.85f, 0.87f)),
            Width,
            Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.StarRailStyleId], [bodyStyle]));
        var coolShadow = session.Capture(
            MakeShadowHueScene(new(0.73f, 0.71f, 0.84f)),
            Width,
            Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.StarRailStyleId], [bodyStyle]));
        var pWarmShadow = Pixel(warmShadow, Width / 2, Height / 2);
        var pCoolShadow = Pixel(coolShadow, Width / 2, Height / 2);
        Assert.True(pWarmShadow[0] - pWarmShadow[2] > pCoolShadow[0] - pCoolShadow[2] + 15);

        // 2) Lit-gated additive SphereMap: enhances lit side, does not wash out shadowed side.
        OriginalFrameScene MakeSphereScene(Vector3 normal, OriginalSphereMode sphereMode)
        {
            var vertices = new SceneVertex[]
            {
                new(new(-0.8f, -0.5f, 0), normal, new(0.5f, 0.5f)),
                new(new(0.8f, -0.5f, 0), normal, new(0.5f, 0.5f)),
                new(new(0.8f, 0.5f, 0), normal, new(0.5f, 0.5f)),
                new(new(-0.8f, 0.5f, 0), normal, new(0.5f, 0.5f)),
            };
            var sphereTex = new SceneTexture("sphere-add", 1, 1, [160, 160, 160, 255]);
            var scene = new SceneSnapshot(
                vertices,
                [0, 2, 1, 0, 3, 2],
                [new("sphere-mat", 0, 6, new(0.5f, 0.5f, 0.5f, 1f), Vector3.Zero, Vector3.Zero, 1)],
                [sphereTex],
                camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
                lightDirection: -Vector3.UnitZ);
            return new(
                new(scene, [new(Vector3.One, sphereMode == OriginalSphereMode.Add ? 0 : -1, sphereMode, true)],
                    new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
        }

        var mapSingle = T8cTestHelpers.CreateDirectMap([T8cTestHelpers.StarRailStyleId], [bodyStyle]);
        var litNoSphere = Pixel(session.Capture(MakeSphereScene(-Vector3.UnitZ, OriginalSphereMode.None), Width, Height, surfaceStyles: mapSingle), Width / 2, Height / 2);
        var litAddSphere = Pixel(session.Capture(MakeSphereScene(-Vector3.UnitZ, OriginalSphereMode.Add), Width, Height, surfaceStyles: mapSingle), Width / 2, Height / 2);
        var darkNoSphere = Pixel(session.Capture(MakeSphereScene(Vector3.UnitZ, OriginalSphereMode.None), Width, Height, surfaceStyles: mapSingle), Width / 2, Height / 2);
        var darkAddSphere = Pixel(session.Capture(MakeSphereScene(Vector3.UnitZ, OriginalSphereMode.Add), Width, Height, surfaceStyles: mapSingle), Width / 2, Height / 2);
        Assert.True(litAddSphere[0] > litNoSphere[0] + 25);
        Assert.Equal(darkNoSphere, darkAddSphere);

        // 3) Backface darkening on double-sided geometry.
        var frontBackVerts = new SceneVertex[]
        {
            new(new(-0.8f, 0.2f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, 0.2f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, 0.9f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(-0.8f, 0.9f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(-0.8f, -0.9f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, -0.9f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, -0.2f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(-0.8f, -0.2f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
        };
        var fbScene = new SceneSnapshot(
            frontBackVerts,
            [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7],
            [new("front", 0, 6, new(0.7f, 0.7f, 0.7f, 1f), Vector3.Zero, Vector3.Zero, 1),
             new("back", 6, 6, new(0.7f, 0.7f, 0.7f, 1f), Vector3.Zero, Vector3.Zero, 1)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
            lightDirection: -Vector3.UnitZ);
        var fbFrame = new OriginalFrameScene(
            new(fbScene, [new(Vector3.One, DoubleSided: true), new(Vector3.One, DoubleSided: true)],
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
        var fbRendered = session.Capture(
            fbFrame,
            Width,
            Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.StarRailStyleId, T8cTestHelpers.StarRailStyleId], [bodyStyle, bodyStyle]));
        var pFront = Pixel(fbRendered, Width / 2, Height / 3);
        var pBack = Pixel(fbRendered, Width / 2, Height * 2 / 3);
        Assert.True(pFront[0] > pBack[0] + 15);

        // 4) Default Face role weakens shadows noticeably compared with Body in identical grazing/dark lighting.
        var starRailPlugin = TestStylePlugins.GetStyle(T8cTestHelpers.StarRailStyleId);
        Assert.True(starRailPlugin.DefaultFaceEye.FaceNormalShadeStrength <= 0.2f);
        Assert.True(starRailPlugin.DefaultFaceEye.FaceGeometricShadowStrength <= 0.15f);
        var faceShading = D3D12StylizedShadingCatalog.ResolveForRole(defaultShading, D3D12CharacterMaterialRole.Face);
        var faceStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Face,
            FaceNormalShadeStrength: starRailPlugin.DefaultFaceEye.FaceNormalShadeStrength,
            FaceGeometricShadowStrength: starRailPlugin.DefaultFaceEye.FaceGeometricShadowStrength,
            EyeGeometricShadowStrength: starRailPlugin.DefaultFaceEye.EyeGeometricShadowStrength,
            StylizedShading: faceShading);
        var darkBody = session.Capture(
            MakeShadowHueScene(new(0.97f, 0.85f, 0.87f)),
            Width,
            Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.StarRailStyleId], [bodyStyle]));
        var darkFace = session.Capture(
            MakeShadowHueScene(new(0.97f, 0.85f, 0.87f)),
            Width,
            Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.StarRailStyleId], [faceStyle]));
        var pDarkBody = Pixel(darkBody, Width / 2, Height / 2);
        var pDarkFace = Pixel(darkFace, Width / 2, Height / 2);
        Assert.True(
            pDarkFace[0] > pDarkBody[0] + 20 && pDarkFace[1] > pDarkBody[1] + 30 && pDarkFace[2] > pDarkBody[2] + 35,
            $"pDarkBody=({pDarkBody[0]},{pDarkBody[1]},{pDarkBody[2]}) pDarkFace=({pDarkFace[0]},{pDarkFace[1]},{pDarkFace[2]})");
        var darkNeutralBody = session.Capture(
            MakeShadowHueScene(new(0.88f, 0.89f, 0.96f)),
            Width,
            Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.StarRailStyleId], [bodyStyle]));
        var pDarkNeutralBody = Pixel(darkNeutralBody, Width / 2, Height / 2);
        Assert.True(pDarkFace[0] > pDarkNeutralBody[0] + 35);
    }

    private static StyleMaterialBindingData RampBinding(
        int lightmap,
        int warmRamp,
        int coolRamp = -1,
        double stripCount = 8,
        float rampMix = 1f,
        float shadowSoftness = 1f,
        float shadowStrength = 1f,
        float specularStrength = 1f,
        float specularPower = 10f,
        string rampEncoding = "Srgb",
        string shadowChannel = "Green",
        string specularChannel = "Blue")
    {
        var slots = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["lightmap"] = lightmap,
            ["warmRamp"] = warmRamp,
        };
        if (coolRamp >= 0) slots["coolRamp"] = coolRamp;
        return new StyleMaterialBindingData(
            StyleId: T8cTestHelpers.StarRailStyleId,
            ModeId: "lightmap-ramp",
            TextureSlots: slots,
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["stripCount"] = stripCount,
                ["rampMix"] = rampMix,
                ["shadowSoftness"] = shadowSoftness,
                ["shadowStrength"] = shadowStrength,
                ["specularStrength"] = specularStrength,
                ["specularPower"] = specularPower,
            },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rampEncoding"] = rampEncoding,
                ["shadowChannel"] = shadowChannel,
                ["specularChannel"] = specularChannel,
            });
    }

    private static D3D12SurfaceStyleMap FaceMap(StyleMaterialBindingData binding)
        => T8cTestHelpers.CreateDirectMap(
            [T8cTestHelpers.StarRailStyleId, T8cTestHelpers.MmdStyleId],
            [T8cTestHelpers.MaterialWithBinding(T8cTestHelpers.StarRailStyleId, binding, D3D12CharacterMaterialRole.Face, 1f, 1f), new()]);

    private static D3D12SurfaceStyleMap RampMap(StyleMaterialBindingData binding)
        => T8cTestHelpers.CreateDirectMap(
            [T8cTestHelpers.StarRailStyleId, T8cTestHelpers.MmdStyleId],
            [T8cTestHelpers.MaterialWithBinding(T8cTestHelpers.StarRailStyleId, binding, D3D12CharacterMaterialRole.Body), new()]);

    private static OriginalFrameScene FaceChannelFixture(byte[] texBytes)
    {
        var vertices = new List<SceneVertex>();
        foreach (float y in new[] { .55f, -.55f })
        {
            vertices.AddRange([
                new(new(-.8f, y - .35f, 0), Vector3.UnitX, new(.375f, .5f)),
                new(new(.8f, y - .35f, 0), Vector3.UnitX, new(.375f, .5f)),
                new(new(.8f, y + .35f, 0), Vector3.UnitX, new(.375f, .5f)),
                new(new(-.8f, y + .35f, 0), Vector3.UnitX, new(.375f, .5f)),
            ]);
        }
        var textures = new List<SceneTexture> { new("face-r-vs-a", 4, 1, texBytes) };
        var binding = new OriginalStyleMaterialBinding(new(.2f), DoubleSided: true);
        var scene = new SceneSnapshot(
            vertices.ToArray(),
            [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6],
            [
                new("face", 0, 6, new(.6f, .4f, .2f, 1), Vector3.Zero, Vector3.Zero, 1),
                new("mmd-body", 6, 6, new(.6f, .4f, .2f, 1), Vector3.Zero, Vector3.Zero, 1),
            ],
            textures,
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, .1f, 20),
            lightDirection: Vector3.UnitX);
        return new(new(scene, [binding, binding], new(new(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero)
            {
                ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: new(ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
                        RimStrength: 0f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, HairAnisotropicSpecularStrength: 0f,
                        EnableToonMultiLightBanding: false),
                    Shadow: new(EnableContactShadow: false))
            });
    }

    private static SceneTexture MakeRampTexture(
        (byte R, byte G, byte B) row0Dark,
        (byte R, byte G, byte B) row0Lit,
        (byte R, byte G, byte B) row4Dark,
        (byte R, byte G, byte B) row4Lit)
    {
        const int w = 4, h = 8;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                bool lit = x >= w / 2;
                (byte r, byte g, byte b) c = y switch
                {
                    7 => lit ? row0Lit : row0Dark,
                    3 => lit ? row4Lit : row4Dark,
                    _ => ((byte)128, (byte)128, (byte)128),
                };
                int offset = (y * w + x) * 4;
                rgba[offset] = c.r;
                rgba[offset + 1] = c.g;
                rgba[offset + 2] = c.b;
                rgba[offset + 3] = 255;
            }
        }
        return new("ramp-4x8", w, h, rgba);
    }

    private static OriginalFrameScene RampScene(SceneTexture lightmap, SceneTexture warmRamp, SceneTexture coolRamp)
    {
        var vertices = new List<SceneVertex>();
        foreach (float y in new[] { .55f, -.55f })
        {
            vertices.AddRange([
                new(new(-.8f, y - .35f, 0), -Vector3.UnitZ, new(.5f, .5f)),
                new(new(.8f, y - .35f, 0), -Vector3.UnitZ, new(.5f, .5f)),
                new(new(.8f, y + .35f, 0), -Vector3.UnitZ, new(.5f, .5f)),
                new(new(-.8f, y + .35f, 0), -Vector3.UnitZ, new(.5f, .5f)),
            ]);
        }
        var binding = new OriginalStyleMaterialBinding(new(.2f), DoubleSided: true);
        var scene = new SceneSnapshot(
            vertices.ToArray(),
            [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6],
            [
                new("ramp-body", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1),
                new("mmd-control", 6, 6, new(.5f, .5f, .5f, 1), Vector3.Zero, Vector3.Zero, 1),
            ],
            [lightmap, warmRamp, coolRamp],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, .1f, 20),
            lightDirection: -Vector3.UnitZ);
        return new(new(scene, [binding, binding], new(new(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero)
            {
                ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: new(ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
                        RimStrength: 0f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, HairAnisotropicSpecularStrength: 0f,
                        EnableToonMultiLightBanding: false),
                    Shadow: new(EnableContactShadow: false))
            });
    }

    private static byte[] Pixel(RenderedFrame frame, int x, int y) => frame.Rgba.AsSpan((y * Width + x) * 4, 4).ToArray();

    private static void AssertNearPixel(RenderedFrame frame, int x, int y, byte r, byte g, byte b, int tolerance = 2)
    {
        var p = Pixel(frame, x, y);
        Assert.InRange(Math.Abs(p[0] - r), 0, tolerance);
        Assert.InRange(Math.Abs(p[1] - g), 0, tolerance);
        Assert.InRange(Math.Abs(p[2] - b), 0, tolerance);
        Assert.Equal(255, p[3]);
    }
}
