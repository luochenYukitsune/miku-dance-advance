using System.Numerics;
using System.Runtime.InteropServices;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput;
using Mmd.Modern.ViewOutput.D3D12;
using Xunit;

using SceneSnapshot = Mmd.Modern.Core.SceneSnapshot;

namespace Mmd.Modern.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class D3D12WutheringWavesParityTests
{
    private const int Width = 129, Height = 97;

    [Fact]
    public void BodyShaderContainsWarmBandAndRampAndCompilesAcrossVariants()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.WutheringStyleId);
        var bodyModule = Assert.Single(style.GetShaderModules(), m => m.ModuleId == "body");
        Assert.Contains("BodyShadowWarm.w", bodyModule.HlslSource);
        Assert.Contains("3.333333969116211", bodyModule.HlslSource);

        var v2 = (IModernV2RenderingStyleDefinition)style;
        var v2Modules = v2.GetV2ShaderModules();
        Assert.True(v2Modules.Count >= 4, $"Expected all WutheringWaves V2 shader modules, got {v2Modules.Count}.");
        Assert.Contains(v2Modules, m => m.ModuleId == "body");
        foreach (var module in v2Modules)
        {
            if (!string.Equals(module.EntryPoint, StyleV2ShaderAbi.DefaultSurfaceEntryPoint, StringComparison.Ordinal))
                continue;
            var compiled = T8cTestHelpers.CompilePluginV2Surface(T8cTestHelpers.WutheringStyleId, module.ModuleId);
            Assert.Equal([(byte)'D', (byte)'X', (byte)'B', (byte)'C'], compiled[..4]);
        }
    }

    [Fact]
    public void SupportsMaterialRoleGuessingAndBindingAwareClassifyMaterial()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.WutheringStyleId);
        Assert.True(style.SupportsMaterialRoleGuessing);

        var faceBinding = T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0);
        var hairBinding = T8cTestHelpers.StarMcHairBinding(T8cTestHelpers.WutheringStyleId, 0, 1);
        var bodyBinding = T8cTestHelpers.StarMcBodyBinding(T8cTestHelpers.WutheringStyleId, 0, 1, 2, 3);

        // ExplicitRole always wins.
        Assert.Equal(StyleMaterialRole.Eye, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: StyleMaterialRole.Eye, GuessMaterialRoles: false, Bindings: [faceBinding])).ResolvedRole);

        // Binding-aware classification without MaterialName or guessing.
        Assert.Equal(StyleMaterialRole.Face, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: null, GuessMaterialRoles: false, Bindings: [faceBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: null, GuessMaterialRoles: false, Bindings: [hairBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, "前髪", ExplicitRole: null, GuessMaterialRoles: false, Bindings: [bodyBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, "前髪", ExplicitRole: null, GuessMaterialRoles: true, Bindings: [bodyBinding])).ResolvedRole);
        var faceNamedBodyCtx = new StyleMaterialInspectionContext(
            Guid.Empty, 0, "face", ExplicitRole: null, GuessMaterialRoles: true, Bindings: [bodyBinding]);
        var faceNamedBodyClass = style.ClassifyMaterial(faceNamedBodyCtx);
        Assert.Equal(StyleMaterialRole.Body, faceNamedBodyClass.ResolvedRole);
        Assert.True(style.ValidateMaterial(new StyleMaterialValidationContext(
            Guid.Empty, 0, "face", faceNamedBodyClass.ResolvedRole, [bodyBinding], 4)).IsValid);
        Assert.Equal(StyleMaterialRole.Face, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, "顔", ExplicitRole: null, GuessMaterialRoles: true, Bindings: null)).ResolvedRole);

        // Global style parameters advertise their ordinary-PMX scope in all supported locales.
        foreach (var param in style.StyleParameters)
        {
            Assert.NotNull(param.Description);
            Assert.False(string.IsNullOrWhiteSpace(param.Description!.Resolve("en")));
            Assert.False(string.IsNullOrWhiteSpace(param.Description!.Resolve("zh-CN")));
            Assert.False(string.IsNullOrWhiteSpace(param.Description!.Resolve("ja")));
        }

        // Body MatCap preserves legacy shadowSoftness values down to 0.00001.
        var legacySoftBodyBinding = new StyleMaterialBindingData(
            T8cTestHelpers.WutheringStyleId,
            "body",
            TextureSlots: new Dictionary<string, int>(StringComparer.Ordinal) { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 },
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["shadowSoftness"] = 0.0005 });
        Assert.True(style.ValidateMaterial(new StyleMaterialValidationContext(
            Guid.Empty, 0, "body", StyleMaterialRole.Body, [legacySoftBodyBinding], 4)).IsValid);

        // Host binding validator resolves Face/Hair from bindings even when MaterialName is null and guessing is disabled.
        var objId = Guid.NewGuid();
        D3D12ViewPluginMaterialBindings.Validate(
            [],
            [
                new D3D12ViewPluginMaterialBinding(objId, 0, faceBinding),
                new D3D12ViewPluginMaterialBinding(objId, 1, hairBinding),
                new D3D12ViewPluginMaterialBinding(objId, 2, bodyBinding),
            ],
            TestStylePlugins.AllViewCatalog);
    }

    [Fact]
    public void DefaultFaceEyeTreatmentAndShaderAssemblyFollowWarmCelParity()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.WutheringStyleId);
        Assert.True(style.DefaultFaceEye.FaceNormalShadeStrength <= 0.25f);
        Assert.True(style.DefaultFaceEye.FaceGeometricShadowStrength <= 0.15f);
        Assert.True(style.DefaultFaceEye.EyeGeometricShadowStrength <= 0.15f);
        Assert.Equal(new StyleToonResponseDefaults(Threshold: 0.5f, TransitionWidth: 0.1f), style.DefaultToonResponse);
        Assert.Equal(1.50f, style.DefaultRoleTreatments[StyleMaterialRole.Body].TransitionWidthScale);
        Assert.Equal(1.45f, style.DefaultRoleTreatments[StyleMaterialRole.Hair].TransitionWidthScale);

        var defaultModule = Assert.Single(style.GetShaderModules(), m => m.ModuleId == "default");
        Assert.True(defaultModule.Hooks.HasFlag(StyleShaderHookMask.PrimarySurfacePost));
        Assert.True(defaultModule.Hooks.HasFlag(StyleShaderHookMask.FinalEntryPost));
        Assert.True(defaultModule.GeometryRequirements.HasFlag(StyleGeometryRequirements.FrontFace));

        string source = T8cTestHelpers.GetPluginV2SurfaceSource(T8cTestHelpers.WutheringStyleId, "default");
        Assert.Contains("MdaV2EvaluateSurface", source);
        Assert.Contains("WutheringV2RawLightResponse", source);
        Assert.Contains("WutheringV2ComposeTwoZoneCel", source);
        Assert.Contains("rawBandLit = WutheringV2RawLightResponse(", source);
    }

    [Fact]
    public void StyleParametersExposeAllThirteenKeysAndOverrideDefaults()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.WutheringStyleId);
        string[] expectedKeys =
        [
            "shadowStrength", "shadowValue", "shadowHue", "shadowTint",
            "warmColor", "warmStrength", "rimEdge", "rimStrength",
            "saturation", "contrast", "brightness", "outlineValue", "outlineSaturation"
        ];
        Assert.Equal(expectedKeys, style.StyleParameters.Select(p => p.Key).ToArray());

        Assert.True(style.ValidateMaterial(new StyleMaterialValidationContext(
            Guid.Empty, 0, null, StyleMaterialRole.Body,
            [new StyleMaterialBindingData(T8cTestHelpers.WutheringStyleId, "default")], 0)).IsValid);

        StyleDrawContext MakeContext(StyleMaterialBindingData? globals, StyleMaterialRole role = StyleMaterialRole.Body) => new(
            ObjectId: Guid.Empty,
            MaterialIndex: 0,
            MaterialName: "clothes",
            ResolvedRole: role,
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

        Assert.Null(style.BuildMaterialDrawData(MakeContext(null)));
        Assert.Null(style.BuildMaterialDrawData(MakeContext(new StyleMaterialBindingData(T8cTestHelpers.WutheringStyleId, "global"))));

        var globals = new StyleMaterialBindingData(
            StyleId: T8cTestHelpers.WutheringStyleId,
            ModeId: "global",
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["brightness"] = 1.45,
                ["shadowValue"] = 0.42,
                ["warmStrength"] = 0.15,
            });
        var draw = style.BuildMaterialDrawData(MakeContext(globals));
        Assert.NotNull(draw);
        Assert.Equal("default", draw!.ShaderModuleId);
        Assert.NotNull(draw.StylizedShadingOverride);
        Assert.Equal(1.45f, draw.StylizedShadingOverride!.Brightness, 4);
        Assert.Equal(0.42f, draw.StylizedShadingOverride.ShadowValue, 4);
        Assert.Equal(0.15f, draw.StylizedShadingOverride.WarmStrength, 4);
        Assert.Equal(style.DefaultStylizedShading!.Saturation, draw.StylizedShadingOverride.Saturation, 4);

        var eyeDraw = style.BuildMaterialDrawData(MakeContext(globals, StyleMaterialRole.Eye));
        Assert.Equal(0f, eyeDraw!.StylizedShadingOverride!.ShadowStrength, 4);
        Assert.Equal(1.45f, eyeDraw.StylizedShadingOverride.Brightness, 4);
    }

    [Fact]
    public void FaceSdfAlphaEncodingIsValidatedAndEncodedDistinctlyFromGrayRed()
    {
        var grayRed = T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0, encoding: "GrayRed");
        var alpha = T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0, encoding: "Alpha");
        var invalid = T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0, encoding: "Green");

        Assert.True(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.WutheringStyleId, grayRed, D3D12CharacterMaterialRole.Face, 1).IsValid);
        Assert.True(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.WutheringStyleId, alpha, D3D12CharacterMaterialRole.Face, 1).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.WutheringStyleId, invalid, D3D12CharacterMaterialRole.Face, 1).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(T8cTestHelpers.WutheringStyleId,
            T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0, secondaryTextureSlot: 0, encoding: "Alpha"), D3D12CharacterMaterialRole.Face, 2).IsValid);

        var grayDraw = T8cTestHelpers.BuildPluginDraw(T8cTestHelpers.WutheringStyleId, grayRed, D3D12CharacterMaterialRole.Face)!;
        var alphaDraw = T8cTestHelpers.BuildPluginDraw(T8cTestHelpers.WutheringStyleId, alpha, D3D12CharacterMaterialRole.Face)!;

        var grayFloats = MemoryMarshal.Cast<byte, float>(grayDraw.ConstantBufferData.Span);
        var alphaFloats = MemoryMarshal.Cast<byte, float>(alphaDraw.ConstantBufferData.Span);
        Assert.Equal(0f, grayFloats[10]);
        Assert.Equal(1f, alphaFloats[10]);

        var grayMap = T8cTestHelpers.CreateSingleBindingMap(T8cTestHelpers.WutheringStyleId, grayRed, D3D12CharacterMaterialRole.Face);
        var alphaMap = T8cTestHelpers.CreateSingleBindingMap(T8cTestHelpers.WutheringStyleId, alpha, D3D12CharacterMaterialRole.Face);
        Assert.False(D3D12SurfaceStyleMap.Equivalent(grayMap, alphaMap));
    }

    [Fact]
    public void ProfileJsonV14RoundTripsWutheringFaceSdfAlpha()
    {
        var profile = new D3D12MaterialBindingProfile(
            stableId: "wuthering-face-alpha-roundtrip",
            name: "Wuthering Face Alpha Profile",
            layoutFingerprint: new string('b', 64),
            materials:
            [
                new(0, D3D12CharacterMaterialRole.Face, pluginBindings: [T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0, encoding: "Alpha")]),
                new(1, D3D12CharacterMaterialRole.Body),
            ],
            pipelineId: T8cTestHelpers.WutheringStyleId);

        byte[] json = D3D12MaterialBindingProfileJson.Encode(profile);
        var decoded = D3D12MaterialBindingProfileJson.Decode(json, "wuthering-face-alpha-roundtrip");
        Assert.Equal(profile.StableId, decoded.StableId);
        Assert.Equal(profile.PipelineId, decoded.PipelineId);
        Assert.Equal(profile.Materials, decoded.Materials);
    }

    [Fact, Trait("Category", "Gpu")]
    public void DefaultPmxModeAppliesSelfMultiplyShadowWarmBandBackfaceDarkeningSoftEdgeAndWeakFace()
    {
        using var session = new D3D12FrameSession();
        var wwStyle = TestStylePlugins.GetStyle(T8cTestHelpers.WutheringStyleId);
        var defaultShading = D3D12StylePluginAdapter.ToD3D12StylizedShading(wwStyle.DefaultStylizedShading)!;
        var bodyTreatment = D3D12StylePluginAdapter.ToD3D12Treatment(wwStyle.DefaultRoleTreatments[StyleMaterialRole.Body]);
        var bodyStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Body,
            StylizedShading: defaultShading,
            PmxMaterialTreatment: bodyTreatment);

        // 1) Warm yellow terminator band at NdotL ~ 0 vs WarmStrength = 0.
        OriginalFrameScene MakeQuadScene(Vector3 normal, Vector4 diffuse)
        {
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
                [new("body-mat", 0, 6, diffuse, Vector3.Zero, Vector3.Zero, 1)],
                camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
                lightDirection: -Vector3.UnitZ);
            return new(
                new(scene, [new(Vector3.One, DoubleSided: true)], new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
        }

        // With Threshold = 0.5 and width = 0.30, NdotL = 0.08 gives t = (0.08 - (-0.15)) / 0.30 = 0.7667 -> smoothstep c = 0.861 (inside [0.803, 0.92] warm band).
        var terminatorNormal = Vector3.Normalize(new Vector3(MathF.Sqrt(1f - 0.08f * 0.08f), 0f, -0.08f));
        var termNoWarm = bodyStyle with { StylizedShading = defaultShading with { WarmStrength = 0f } };
        var pTermWarm = Pixel(session.Capture(MakeQuadScene(terminatorNormal, new(0.7f, 0.7f, 0.7f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId], [bodyStyle])), Width / 2, Height / 2);
        var pTermNoWarm = Pixel(session.Capture(MakeQuadScene(terminatorNormal, new(0.7f, 0.7f, 0.7f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId], [termNoWarm])), Width / 2, Height / 2);
        Assert.True(pTermWarm[0] - pTermWarm[2] > pTermNoWarm[0] - pTermNoWarm[2] + 10,
            $"Expected warm terminator lift: warm=({pTermWarm[0]},{pTermWarm[1]},{pTermWarm[2]}) vs noWarm=({pTermNoWarm[0]},{pTermNoWarm[1]},{pTermNoWarm[2]})");

        // 2) Saturation-preserving self-multiply shadow at NdotL < -0.3 vs warm/peach diffuse.
        var darkNormal = Vector3.Normalize(new Vector3(0.4f, 0f, 0.9f));
        var pDarkColor = Pixel(session.Capture(MakeQuadScene(darkNormal, new(0.90f, 0.55f, 0.40f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId], [bodyStyle])), Width / 2, Height / 2);
        var pLitColor = Pixel(session.Capture(MakeQuadScene(-Vector3.UnitZ, new(0.90f, 0.55f, 0.40f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId], [bodyStyle])), Width / 2, Height / 2);
        Assert.True(pDarkColor[0] < pLitColor[0] && pDarkColor[0] > pDarkColor[2] + 30);

        // 3) Backface darkening on double-sided geometry.
        var fbVerts = new SceneVertex[]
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
            fbVerts,
            [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7],
            [new("front", 0, 6, new(0.7f, 0.7f, 0.7f, 1f), Vector3.Zero, Vector3.Zero, 1),
             new("back", 6, 6, new(0.7f, 0.7f, 0.7f, 1f), Vector3.Zero, Vector3.Zero, 1)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
            lightDirection: -Vector3.UnitZ);
        var fbFrame = new OriginalFrameScene(
            new(fbScene, [new(Vector3.One, DoubleSided: true), new(Vector3.One, DoubleSided: true)],
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
        var fbRendered = session.Capture(fbFrame, Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId, T8cTestHelpers.WutheringStyleId], [bodyStyle, bodyStyle]));
        var pFront = Pixel(fbRendered, Width / 2, Height / 3);
        var pBack = Pixel(fbRendered, Width / 2, Height * 2 / 3);
        Assert.True(pFront[0] > pBack[0] + 15);

        // 4) Weakened default Face shadow compared with Body.
        var faceShading = D3D12StylizedShadingCatalog.ResolveForRole(defaultShading, D3D12CharacterMaterialRole.Face);
        var faceStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Face,
            FaceNormalShadeStrength: wwStyle.DefaultFaceEye.FaceNormalShadeStrength,
            FaceGeometricShadowStrength: wwStyle.DefaultFaceEye.FaceGeometricShadowStrength,
            EyeGeometricShadowStrength: wwStyle.DefaultFaceEye.EyeGeometricShadowStrength,
            StylizedShading: faceShading);
        var pBodyDark = Pixel(session.Capture(MakeQuadScene(darkNormal, new(0.8f, 0.8f, 0.8f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId], [bodyStyle])), Width / 2, Height / 2);
        var pFaceDark = Pixel(session.Capture(MakeQuadScene(darkNormal, new(0.8f, 0.8f, 0.8f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId], [faceStyle])), Width / 2, Height / 2);
        Assert.True(pFaceDark[0] > pBodyDark[0] + 20 && pFaceDark[2] > pBodyDark[2] + 25);

        // 5) Softer shadow edge (0.30 raw NdotL) vs narrow TransitionWidthScale = 0.50 (0.10 raw NdotL) at NdotL = -0.06.
        var softEdgeNormal = Vector3.Normalize(new Vector3(MathF.Sqrt(1f - 0.06f * 0.06f), 0f, 0.06f));
        var narrowBody = bodyStyle with { PmxMaterialTreatment = bodyTreatment! with { TransitionWidthScale = 0.5f } };
        var pSoft = Pixel(session.Capture(MakeQuadScene(softEdgeNormal, new(0.7f, 0.7f, 0.7f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId], [bodyStyle])), Width / 2, Height / 2);
        var pNarrow = Pixel(session.Capture(MakeQuadScene(softEdgeNormal, new(0.7f, 0.7f, 0.7f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId], [narrowBody])), Width / 2, Height / 2);
        Assert.True(pSoft[0] > pNarrow[0] + 10, $"Expected softer edge at NdotL=-0.06: soft={pSoft[0]} vs narrow={pNarrow[0]}");
    }

    [Fact, Trait("Category", "Gpu")]
    public void GlobalStyleParametersAffectOrdinaryPmxRenderWithoutBreakingCoverage()
    {
        using var session = new D3D12FrameSession();
        var vertices = new SceneVertex[]
        {
            new(new(-0.8f, -0.5f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, -0.5f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(0.8f, 0.5f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
            new(new(-0.8f, 0.5f, 0), -Vector3.UnitZ, new(0.5f, 0.5f)),
        };
        var scene = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2],
            [new("clothes", 0, 6, new(0.5f, 0.4f, 0.3f, 1f), Vector3.Zero, Vector3.Zero, 1)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
            lightDirection: -Vector3.UnitZ);
        var frame = new OriginalFrameScene(
            new(scene, [new(new(0.2f), DoubleSided: true)], new(new(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero) {
                ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: new(ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
                        RimStrength: 0f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, HairAnisotropicSpecularStrength: 0f,
                        EnableToonMultiLightBanding: false),
                    Shadow: new(EnableContactShadow: false)) });

        var objId = Guid.NewGuid();
        var binding = new SceneRenderingStyleBinding(objId, new(T8cTestHelpers.WutheringStyleId), ModelRole.Character, 0, 1, true);
        var baseline = D3D12ViewRenderingStyles.Resolve(frame, TestStylePlugins.AllPresetCatalog, [binding], styleCatalog: TestStylePlugins.AllViewCatalog);

        var globalOverride = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            [T8cTestHelpers.WutheringStyleId] = new StyleMaterialBindingData(
                T8cTestHelpers.WutheringStyleId,
                "global",
                NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["brightness"] = 1.6 })
        };
        var brightened = D3D12ViewRenderingStyles.Resolve(frame, TestStylePlugins.AllPresetCatalog, [binding],
            styleCatalog: TestStylePlugins.AllViewCatalog, styleGlobalParameters: globalOverride);

        var baseImg = session.Capture(baseline.Scene, Width, Height, surfaceStyles: baseline.SurfaceStyles);
        var brightImg = session.Capture(brightened.Scene, Width, Height, surfaceStyles: brightened.SurfaceStyles);

        var pBase = Pixel(baseImg, Width / 2, Height / 2);
        var pBright = Pixel(brightImg, Width / 2, Height / 2);
        Assert.True(pBright[0] > pBase[0] + 15);
        for (int i = 3; i < baseImg.Rgba.Length; i += 4)
            Assert.Equal(baseImg.Rgba[i], brightImg.Rgba[i]);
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
        var binding = new OriginalStyleMaterialBinding(new(.2f), DoubleSided: true);
        var scene = new SceneSnapshot(
            vertices.ToArray(),
            [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6],
            [
                new("face", 0, 6, new(.6f, .4f, .2f, 1), Vector3.Zero, Vector3.Zero, 1),
                new("mmd-body", 6, 6, new(.6f, .4f, .2f, 1), Vector3.Zero, Vector3.Zero, 1),
            ],
            [new("face-r-vs-a", 4, 1, texBytes)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, .1f, 20),
            lightDirection: Vector3.UnitX);
        var faceScene = new OriginalFrameScene(
            new(scene, [binding, binding], new(new(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero) {
                ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: new(ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
                        RimStrength: 0f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, HairAnisotropicSpecularStrength: 0f,
                        EnableToonMultiLightBanding: false),
                    Shadow: new(EnableContactShadow: false)) });

        D3D12SurfaceStyleMap FaceMap(StyleMaterialBindingData sdfBinding)
            => T8cTestHelpers.CreateDirectMap(
                [T8cTestHelpers.WutheringStyleId, T8cTestHelpers.MmdStyleId],
                [T8cTestHelpers.MaterialWithBinding(T8cTestHelpers.WutheringStyleId, sdfBinding, D3D12CharacterMaterialRole.Face, 1f, 1f), new()]);

        var grayLeft = session.Capture(faceScene, Width, Height,
            surfaceStyles: FaceMap(T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0, transition: .1f, encoding: "GrayRed")));
        var alphaLeft = session.Capture(faceScene, Width, Height,
            surfaceStyles: FaceMap(T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0, transition: .1f, encoding: "Alpha")));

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
        var grayRight = session.Capture(faceScene, Width, Height,
            surfaceStyles: FaceMap(T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0, right: -Vector3.UnitX, transition: .1f, encoding: "GrayRed")));
        var alphaRight = session.Capture(faceScene, Width, Height,
            surfaceStyles: FaceMap(T8cTestHelpers.FaceSdfBinding(T8cTestHelpers.WutheringStyleId, 0, right: -Vector3.UnitX, transition: .1f, encoding: "Alpha")));
        D3D12OriginalFrameTests.AssertPixel(grayRight, Width / 2, Height / 3, shadowExpected);
        D3D12OriginalFrameTests.AssertPixel(alphaRight, Width / 2, Height / 3, litExpected);
    }

    [Fact]
    public void BodyShadowSoftnessDescriptorMatchesValidationBounds()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.WutheringStyleId);
        var bodyMode = Assert.Single(style.MaterialModes, m => m.ModeId == "body");
        var softness = Assert.Single(bodyMode.Parameters, p => p.Key == "shadowSoftness");
        Assert.Equal(0.00001, softness.MinNumber);
        Assert.Equal(1.0, softness.MaxNumber);

        static StyleMaterialBindingData BodySoftnessBinding(double softnessValue)
        {
            var baseBinding = T8cTestHelpers.StarMcBodyBinding(T8cTestHelpers.WutheringStyleId, 0, 1, 2, 3);
            var nums = new Dictionary<string, double>(baseBinding.NumberValues!, StringComparer.Ordinal)
            {
                ["shadowSoftness"] = softnessValue
            };
            return baseBinding with { NumberValues = nums };
        }

        Assert.True(T8cTestHelpers.ValidateMaterialBinding(
            T8cTestHelpers.WutheringStyleId,
            BodySoftnessBinding(0.00001),
            D3D12CharacterMaterialRole.Body, 4).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(
            T8cTestHelpers.WutheringStyleId,
            BodySoftnessBinding(0.000009),
            D3D12CharacterMaterialRole.Body, 4).IsValid);
        Assert.False(T8cTestHelpers.ValidateMaterialBinding(
            T8cTestHelpers.WutheringStyleId,
            BodySoftnessBinding(1.01),
            D3D12CharacterMaterialRole.Body, 4).IsValid);
    }

    [Fact, Trait("Category", "Gpu")]
    public void DefaultPmxModeZeroNormalFallbackAvoidsNanAndUsesCanonicalDirection()
    {
        using var session = new D3D12FrameSession();
        var wwStyle = TestStylePlugins.GetStyle(T8cTestHelpers.WutheringStyleId);
        var defaultShading = D3D12StylePluginAdapter.ToD3D12StylizedShading(wwStyle.DefaultStylizedShading)!;
        var bodyTreatment = D3D12StylePluginAdapter.ToD3D12Treatment(wwStyle.DefaultRoleTreatments[StyleMaterialRole.Body]);
        var bodyStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Body,
            StylizedShading: defaultShading,
            PmxMaterialTreatment: bodyTreatment);
        var map = T8cTestHelpers.CreateDirectMap([T8cTestHelpers.WutheringStyleId], [bodyStyle]);

        OriginalFrameScene MakeQuadScene(Vector3 normal, Vector3 lightDir)
        {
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
                [new("body-mat", 0, 6, new(0.7f, 0.7f, 0.7f, 1f), Vector3.Zero, Vector3.Zero, 1)],
                camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
                lightDirection: lightDir);
            return new(
                new(scene, [new(Vector3.One, DoubleSided: true)], new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero));
        }

        // MdaPSSurfaceCore normalizes v.Normal before calling MdaStylePrimarySurfacePost, so zero-normal inputs
        // reach PrimarySurfacePost with shadowed base luminance regardless of lightDir; PrimarySurfacePost's
        // canonical float3(0, 0, -1) fallback avoids normalize(0) NaN and applies self-multiply shadow only
        // when the fallback normal opposes the light.
        var pZeroLitFallback = Pixel(session.Capture(MakeQuadScene(Vector3.Zero, -Vector3.UnitZ), Width, Height, surfaceStyles: map), Width / 2, Height / 2);
        var pZeroShadowFallback = Pixel(session.Capture(MakeQuadScene(Vector3.Zero, Vector3.UnitZ), Width, Height, surfaceStyles: map), Width / 2, Height / 2);
        Assert.Equal(255, pZeroLitFallback[3]);
        Assert.Equal(255, pZeroShadowFallback[3]);
        Assert.True(pZeroLitFallback[0] > pZeroShadowFallback[0] && pZeroLitFallback[1] > pZeroShadowFallback[1] && pZeroLitFallback[2] > pZeroShadowFallback[2]);
        Assert.True(pZeroShadowFallback[0] > 50 && pZeroShadowFallback[1] > 50 && pZeroShadowFallback[2] > 50);
    }

    private static byte[] Pixel(RenderedFrame frame, int x, int y) => frame.Rgba.AsSpan((y * Width + x) * 4, 4).ToArray();
}
