using System.Numerics;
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
public sealed class D3D12EndfieldParityTests
{
    private const int Width = 129, Height = 97;

    [Fact]
    public void DefaultModuleCompilesAllVariantsWithoutSpecularHookAndKeepsNullStylizedGuard()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.EndfieldStyleId);
        var defaultModule = Assert.Single(style.GetShaderModules(), m => m.ModuleId == "default");
        Assert.True(defaultModule.Hooks.HasFlag(StyleShaderHookMask.PrimarySurfacePost));
        Assert.True(defaultModule.Hooks.HasFlag(StyleShaderHookMask.FinalEntryPost));
        Assert.False(defaultModule.Hooks.HasFlag(StyleShaderHookMask.Specular));
        Assert.True(defaultModule.GeometryRequirements.HasFlag(StyleGeometryRequirements.FrontFace));

        var v2 = (IModernV2RenderingStyleDefinition)style;
        var v2Modules = v2.GetV2ShaderModules();
        Assert.True(v2Modules.Count >= 5, $"Expected all Endfield V2 shader modules, got {v2Modules.Count}.");
        var v2Default = Assert.Single(v2Modules, m => m.ModuleId == "default");
        Assert.Contains("MdaV2EvaluateSurface", v2Default.HlslSource);
        Assert.Contains("EndfieldV2LightResponse", v2Default.HlslSource);
        Assert.Contains("0.604", v2Default.HlslSource);
        Assert.DoesNotContain("CharacterMainToon(", v2Default.HlslSource);

        foreach (var module in v2Modules)
        {
            if (!string.Equals(module.EntryPoint, StyleV2ShaderAbi.DefaultSurfaceEntryPoint, StringComparison.Ordinal))
                continue;
            byte[] compiled = T8cTestHelpers.CompilePluginV2Surface(T8cTestHelpers.EndfieldStyleId, module.ModuleId);
            Assert.Equal([(byte)'D', (byte)'X', (byte)'B', (byte)'C'], compiled[..4]);
        }
    }

    [Fact]
    public void SupportsMaterialRoleGuessingAndBindingAwareClassifyMaterial()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.EndfieldStyleId);
        Assert.True(style.SupportsMaterialRoleGuessing);

        var faceBinding = T8cTestHelpers.EndfieldFaceSdfBinding(0, 1);
        var hairBinding = T8cTestHelpers.EndfieldHairBinding(0);
        var rimBinding = T8cTestHelpers.EndfieldRimBinding(new Vector3(0.5f), Vector3.One);
        var matcapBinding = T8cTestHelpers.EndfieldMatcapBinding(0, 1, 2, coupleEndfieldPalette: true);

        // ExplicitRole always wins.
        Assert.Equal(StyleMaterialRole.Eye, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: StyleMaterialRole.Eye, GuessMaterialRoles: false, Bindings: [faceBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: StyleMaterialRole.Body, GuessMaterialRoles: false, Bindings: [matcapBinding, hairBinding])).ResolvedRole);

        // Binding-aware classification without MaterialName or guessing.
        Assert.Equal(StyleMaterialRole.Face, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: null, GuessMaterialRoles: false, Bindings: [faceBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: null, GuessMaterialRoles: false, Bindings: [hairBinding])).ResolvedRole);

        // Coupled multi-bindings resolve Hair regardless of list order even with null name & GuessMaterialRoles=false.
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: null, GuessMaterialRoles: false, Bindings: [matcapBinding, hairBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: null, GuessMaterialRoles: false, Bindings: [hairBinding, matcapBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, ExplicitRole: null, GuessMaterialRoles: false, Bindings: [rimBinding, hairBinding])).ResolvedRole);

        // Surface modes without hair/face-sdf keep guessed Body/Hair, but fall back to Body if name guesses an incompatible role like Face.
        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, "前髪", ExplicitRole: null, GuessMaterialRoles: false, Bindings: [matcapBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, "前髪", ExplicitRole: null, GuessMaterialRoles: true, Bindings: [matcapBinding])).ResolvedRole);
        var faceNamedRimCtx = new StyleMaterialInspectionContext(
            Guid.Empty, 0, "face", ExplicitRole: null, GuessMaterialRoles: true, Bindings: [rimBinding]);
        var faceNamedRimClass = style.ClassifyMaterial(faceNamedRimCtx);
        Assert.Equal(StyleMaterialRole.Body, faceNamedRimClass.ResolvedRole);
        Assert.True(style.ValidateMaterial(new StyleMaterialValidationContext(
            Guid.Empty, 0, "face", faceNamedRimClass.ResolvedRole, [rimBinding], 0)).IsValid);
        Assert.Equal(StyleMaterialRole.Face, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, "顔", ExplicitRole: null, GuessMaterialRoles: true, Bindings: null)).ResolvedRole);

        // Host binding validator resolves Face/Hair/Body from bindings without ExplicitRole or MaterialName.
        var objId = Guid.NewGuid();
        var coupledHairMatcap = T8cTestHelpers.EndfieldMatcapBinding(0, 1, 2, baseColor: Vector3.One, coupleEndfieldPalette: true);
        D3D12ViewPluginMaterialBindings.Validate(
            [],
            [
                new D3D12ViewPluginMaterialBinding(objId, 0, faceBinding),
                new D3D12ViewPluginMaterialBinding(objId, 1, coupledHairMatcap),
                new D3D12ViewPluginMaterialBinding(objId, 1, hairBinding),
                new D3D12ViewPluginMaterialBinding(objId, 2, matcapBinding),
            ],
            TestStylePlugins.AllViewCatalog);
    }

    [Fact]
    public void DefaultFaceEyeTreatmentAndStylizedDefaultsProvideBrightCleanCelShading()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.EndfieldStyleId);
        Assert.True(style.DefaultFaceEye.FaceNormalShadeStrength <= 0.25f);
        Assert.True(style.DefaultFaceEye.FaceGeometricShadowStrength <= 0.15f);
        Assert.True(style.DefaultFaceEye.EyeGeometricShadowStrength <= 0.15f);
        Assert.Equal(new StyleToonResponseDefaults(Threshold: 0.5f, TransitionWidth: 0.1f), style.DefaultToonResponse);

        var stylized = Assert.IsType<StyleStylizedShadingParameters>(style.DefaultStylizedShading);
        Assert.True(stylized.Brightness >= 1.25f);
        Assert.Equal(0f, stylized.Contrast);
        Assert.True(stylized.ShadowValue >= 0.75f);
        Assert.True(stylized.RimStrength >= 0.35f);

        var bodyTreatment = D3D12StylePluginAdapter.ToD3D12Treatment(style.DefaultRoleTreatments[StyleMaterialRole.Body]);
        var hairTreatment = D3D12StylePluginAdapter.ToD3D12Treatment(style.DefaultRoleTreatments[StyleMaterialRole.Hair]);
        bodyTreatment.Validate();
        hairTreatment.Validate();
        Assert.Equal(new D3D12PmxMaterialTreatment(1f, .6f, -.08f, 1.25f), bodyTreatment);
        Assert.Equal(new D3D12PmxMaterialTreatment(1f, .7f, -.05f, 1.2f, .3f, .12f), hairTreatment);
    }

    [Fact]
    public void StyleParametersExposeAllThirteenKeysAndOverrideDefaults()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.EndfieldStyleId);
        string[] expectedKeys =
        [
            "shadowStrength", "shadowValue", "shadowHue", "shadowTint",
            "warmColor", "warmStrength", "rimEdge", "rimStrength",
            "saturation", "contrast", "brightness", "outlineValue", "outlineSaturation"
        ];
        Assert.Equal(expectedKeys, style.StyleParameters.Select(p => p.Key).ToArray());
        foreach (var param in style.StyleParameters)
        {
            Assert.NotNull(param.Description);
            Assert.False(string.IsNullOrWhiteSpace(param.Description!.Resolve("en")));
            Assert.False(string.IsNullOrWhiteSpace(param.Description!.Resolve("zh-CN")));
            Assert.False(string.IsNullOrWhiteSpace(param.Description!.Resolve("ja")));
        }

        Assert.True(style.ValidateMaterial(new StyleMaterialValidationContext(
            Guid.Empty, 0, null, StyleMaterialRole.Body,
            [new StyleMaterialBindingData(T8cTestHelpers.EndfieldStyleId, "default")], 0)).IsValid);

        StyleDrawContext MakeContext(
            StyleMaterialBindingData? globals,
            StyleMaterialRole role = StyleMaterialRole.Body,
            IReadOnlyList<StyleMaterialBindingData>? bindings = null) => new(
            ObjectId: Guid.Empty,
            MaterialIndex: 0,
            MaterialName: "clothes",
            ResolvedRole: role,
            Bindings: bindings ?? [],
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
        Assert.Null(style.BuildMaterialDrawData(MakeContext(new StyleMaterialBindingData(T8cTestHelpers.EndfieldStyleId, "global"))));

        // Inactive rim binding without global overrides remains equivalent to null draw override.
        var inactiveRim = T8cTestHelpers.EndfieldRimBinding(new Vector3(0.5f), Vector3.One, edgeStrength: 0f);
        var inactiveRimDraw = style.BuildMaterialDrawData(MakeContext(null, bindings: [inactiveRim]));
        Assert.NotNull(inactiveRimDraw);
        Assert.Equal("default", inactiveRimDraw!.ShaderModuleId);
        Assert.Null(inactiveRimDraw.StylizedShadingOverride);

        var globals = new StyleMaterialBindingData(
            StyleId: T8cTestHelpers.EndfieldStyleId,
            ModeId: "global",
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["brightness"] = 1.55,
                ["shadowValue"] = 0.65,
                ["warmStrength"] = 0.25,
                ["saturation"] = 5.0, // clamped to 2.0
                ["contrast"] = double.NaN, // ignored
            });
        var draw = style.BuildMaterialDrawData(MakeContext(globals));
        Assert.NotNull(draw);
        Assert.Equal("default", draw!.ShaderModuleId);
        Assert.NotNull(draw.StylizedShadingOverride);
        Assert.Equal(1.55f, draw.StylizedShadingOverride!.Brightness, 4);
        Assert.Equal(0.65f, draw.StylizedShadingOverride.ShadowValue, 4);
        Assert.Equal(0.25f, draw.StylizedShadingOverride.WarmStrength, 4);
        Assert.Equal(2.0f, draw.StylizedShadingOverride.Saturation, 4);
        Assert.Equal(style.DefaultStylizedShading!.Contrast, draw.StylizedShadingOverride.Contrast, 4);

        var eyeDraw = style.BuildMaterialDrawData(MakeContext(globals, StyleMaterialRole.Eye));
        Assert.Equal(0f, eyeDraw!.StylizedShadingOverride!.ShadowStrength, 4);
        Assert.Equal(1.55f, eyeDraw.StylizedShadingOverride.Brightness, 4);
    }

    [Fact]
    public void EndfieldStyleDefinitionInternalSplitPreservesSingleAssemblyAndPublicApi()
    {
        var def = TestStylePlugins.GetStyle(T8cTestHelpers.EndfieldStyleId);
        var defType = def.GetType();
        Assert.Equal("Mda.StylePlugin.Endfield.EndfieldStyleDefinition", defType.FullName);

        var assembly = defType.Assembly;
        var referencedNames = assembly.GetReferencedAssemblies().Select(static a => a.Name).ToArray();
        Assert.Contains("Mmd.Modern.Plugins.Contracts", referencedNames);
        Assert.DoesNotContain("Mda.StylePlugin.StarRail", referencedNames);
        Assert.DoesNotContain("Mda.StylePlugin.WutheringWaves", referencedNames);
        Assert.DoesNotContain("Mda.StylePlugin.Common", referencedNames);

        Assert.Equal("endfield", defType.GetField("CanonicalStyleId")?.GetValue(null));
        Assert.Equal("face-sdf", defType.GetField("FaceSdfModeId")?.GetValue(null));
        Assert.Equal("hair", defType.GetField("HairModeId")?.GetValue(null));
        Assert.Equal("rim", defType.GetField("RimModeId")?.GetValue(null));
        Assert.Equal("matcap", defType.GetField("MatcapModeId")?.GetValue(null));
        Assert.Equal("palette", defType.GetField("PaletteModeId")?.GetValue(null));
        Assert.Equal("base-image", defType.GetField("BaseImageModeId")?.GetValue(null));
        Assert.Equal("highlight-range", defType.GetField("HighlightRangeModeId")?.GetValue(null));

        Assert.Equal(7, def.MaterialModes.Count);
        Assert.Equal(13, def.StyleParameters.Count);
        // HighlightRange brightness multipliers must count toward the FP16 adapter domain check.
        var domainMatcap = T8cTestHelpers.EndfieldMatcapBinding(
            0, 1, 2,
            baseColor: new Vector3(16f, 16f, 16f),
            baselineStrength: 1f,
            coupleEndfieldPalette: true);
        var domainPalette = T8cTestHelpers.EndfieldPaletteBinding(
            Vector3.Zero,
            emissionStrength: 32f,
            uniformEmissionBlue: 16f,
            lightInfluence: 0f);
        Assert.True(T8dTestHelpers.ValidateEndfield([domainMatcap, domainPalette]).IsValid);
        var brightHr = T8cTestHelpers.EndfieldHighlightRangeBinding(4f, 4f, Vector3.UnitZ);
        Assert.False(T8dTestHelpers.ValidateEndfield([domainMatcap, domainPalette, brightHr]).IsValid);
    }

    [Fact, Trait("Category", "Gpu")]
    public void DefaultPmxModeAppliesHeavyGrazingEdgeHairWaveStriationBackfaceDarkeningAndWeakFace()
    {
        using var session = new D3D12FrameSession();
        var efStyle = TestStylePlugins.GetStyle(T8cTestHelpers.EndfieldStyleId);
        var defaultShading = D3D12StylePluginAdapter.ToD3D12StylizedShading(efStyle.DefaultStylizedShading)!;
        var bodyTreatment = D3D12StylePluginAdapter.ToD3D12Treatment(efStyle.DefaultRoleTreatments[StyleMaterialRole.Body]);
        var hairTreatment = D3D12StylePluginAdapter.ToD3D12Treatment(efStyle.DefaultRoleTreatments[StyleMaterialRole.Hair]);
        var bodyStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Body,
            StylizedShading: defaultShading,
            PmxMaterialTreatment: bodyTreatment);
        var hairStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Hair,
            StylizedShading: defaultShading,
            PmxMaterialTreatment: hairTreatment);

        OriginalFrameScene MakeQuadScene(Vector3 normal, Vector3 lightDir, Vector4 diffuse, float uvX = 0.5f)
        {
            var vertices = new SceneVertex[]
            {
                new(new(-0.8f, -0.5f, 0), normal, new(uvX, 0.5f)),
                new(new(0.8f, -0.5f, 0), normal, new(uvX, 0.5f)),
                new(new(0.8f, 0.5f, 0), normal, new(uvX, 0.5f)),
                new(new(-0.8f, 0.5f, 0), normal, new(uvX, 0.5f)),
            };
            var scene = new SceneSnapshot(
                vertices,
                [0, 2, 1, 0, 3, 2],
                [new("ef-mat", 0, 6, diffuse, Vector3.Zero, Vector3.Zero, 1)],
                camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
                lightDirection: lightDir);
            return new(
                new(scene, [new(Vector3.One, DoubleSided: true)], new(new(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero) {
                    ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                        LightingFeedback: new(ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
                            RimStrength: 0f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, HairAnisotropicSpecularStrength: 0f,
                            EnableToonMultiLightBanding: false),
                        Shadow: new(EnableContactShadow: false)) });
        }

        // 1) Grazing contour weight (厚重效果) with RimStrength = 0 and identical NdotL = 1.
        var noRimBody = bodyStyle with { StylizedShading = defaultShading with { RimStrength = 0f } };
        var grazingNormal = Vector3.Normalize(new Vector3(0.99f, 0f, -0.14f));
        var pFrontOn = Pixel(session.Capture(MakeQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new(0.55f, 0.55f, 0.55f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [noRimBody])), Width / 2, Height / 2);
        var pGrazing = Pixel(session.Capture(MakeQuadScene(grazingNormal, grazingNormal, new(0.55f, 0.55f, 0.55f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [noRimBody])), Width / 2, Height / 2);
        Assert.True(pFrontOn[0] > pGrazing[0] + 6, $"Expected grazing darkening: frontOn={pFrontOn[0]} vs grazing={pGrazing[0]}");
        Assert.Equal(pGrazing[0], pGrazing[1]);
        Assert.Equal(pGrazing[1], pGrazing[2]);

        // 2) Hair-only TexWave UV X-band micro-striation (peak at u = 0.0007854 vs trough at u = 0).
        var noRimHair = hairStyle with { StylizedShading = defaultShading with { RimStrength = 0f } };
        var pHairTrough = Pixel(session.Capture(MakeQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new(0.8f, 0.8f, 0.8f, 1f), uvX: 0f), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [noRimHair])), Width / 2, Height / 2);
        var pHairPeak = Pixel(session.Capture(MakeQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new(0.8f, 0.8f, 0.8f, 1f), uvX: 0.0007854f), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [noRimHair])), Width / 2, Height / 2);
        Assert.True(pHairTrough[0] > pHairPeak[0] + 10, $"Expected hair wave striation: trough={pHairTrough[0]} vs peak={pHairPeak[0]}");

        var pBodyU0 = Pixel(session.Capture(MakeQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new(0.8f, 0.8f, 0.8f, 1f), uvX: 0f), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [noRimBody])), Width / 2, Height / 2);
        var pBodyU1 = Pixel(session.Capture(MakeQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new(0.8f, 0.8f, 0.8f, 1f), uvX: 0.0007854f), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [noRimBody])), Width / 2, Height / 2);
        Assert.Equal(pBodyU0, pBodyU1);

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
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId, T8cTestHelpers.EndfieldStyleId], [bodyStyle, bodyStyle]));
        var pFront = Pixel(fbRendered, Width / 2, Height / 3);
        var pBack = Pixel(fbRendered, Width / 2, Height * 2 / 3);
        Assert.True(pFront[0] > pBack[0] + 15, $"Expected backface darkening: front={pFront[0]} vs back={pBack[0]}");

        // 4) Weakened default Face shadow compared with Body.
        var darkNormal = Vector3.Normalize(new Vector3(0.4f, 0f, 0.9f));
        var faceShading = D3D12StylizedShadingCatalog.ResolveForRole(defaultShading, D3D12CharacterMaterialRole.Face);
        var faceStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Face,
            FaceNormalShadeStrength: efStyle.DefaultFaceEye.FaceNormalShadeStrength,
            FaceGeometricShadowStrength: efStyle.DefaultFaceEye.FaceGeometricShadowStrength,
            EyeGeometricShadowStrength: efStyle.DefaultFaceEye.EyeGeometricShadowStrength,
            StylizedShading: faceShading);
        var pBodyDark = Pixel(session.Capture(MakeQuadScene(darkNormal, -Vector3.UnitZ, new(0.8f, 0.8f, 0.8f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [bodyStyle])), Width / 2, Height / 2);
        var pFaceDark = Pixel(session.Capture(MakeQuadScene(darkNormal, -Vector3.UnitZ, new(0.8f, 0.8f, 0.8f, 1f)), Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [faceStyle])), Width / 2, Height / 2);
        Assert.True(pFaceDark[0] > pBodyDark[0] + 6 && pFaceDark[2] > pBodyDark[2] + 8,
            $"Expected weakened face shadow: face=({pFaceDark[0]},{pFaceDark[1]},{pFaceDark[2]}) vs body=({pBodyDark[0]},{pBodyDark[1]},{pBodyDark[2]})");
        // HighlightRange brightness multipliers must count toward the FP16 adapter domain check.
        var domainMatcap = T8cTestHelpers.EndfieldMatcapBinding(
            0, 1, 2,
            baseColor: new Vector3(16f, 16f, 16f),
            baselineStrength: 1f,
            coupleEndfieldPalette: true);
        var domainPalette = T8cTestHelpers.EndfieldPaletteBinding(
            Vector3.Zero,
            emissionStrength: 32f,
            uniformEmissionBlue: 16f,
            lightInfluence: 0f);
        Assert.True(T8dTestHelpers.ValidateEndfield([domainMatcap, domainPalette]).IsValid);
        var brightHr = T8cTestHelpers.EndfieldHighlightRangeBinding(4f, 4f, Vector3.UnitZ);
        Assert.False(T8dTestHelpers.ValidateEndfield([domainMatcap, domainPalette, brightHr]).IsValid);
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
        var binding = new SceneRenderingStyleBinding(objId, new(T8cTestHelpers.EndfieldStyleId), ModelRole.Character, 0, 1, true);
        var baseline = D3D12ViewRenderingStyles.Resolve(frame, TestStylePlugins.AllPresetCatalog, [binding], styleCatalog: TestStylePlugins.AllViewCatalog);

        var globalOverride = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            [T8cTestHelpers.EndfieldStyleId] = new StyleMaterialBindingData(
                T8cTestHelpers.EndfieldStyleId,
                "global",
                NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["brightness"] = 1.65 },
                VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal) { ["shadowTint"] = [0.6f, 0.8f, 1.0f] })
        };
        var brightened = D3D12ViewRenderingStyles.Resolve(frame, TestStylePlugins.AllPresetCatalog, [binding],
            styleCatalog: TestStylePlugins.AllViewCatalog, styleGlobalParameters: globalOverride);

        var baseImg = session.Capture(baseline.Scene, Width, Height, surfaceStyles: baseline.SurfaceStyles);
        var brightImg = session.Capture(brightened.Scene, Width, Height, surfaceStyles: brightened.SurfaceStyles);

        var pBase = Pixel(baseImg, Width / 2, Height / 2);
        var pBright = Pixel(brightImg, Width / 2, Height / 2);
        Assert.True(pBright[0] > pBase[0] + 10);
        for (int i = 3; i < baseImg.Rgba.Length; i += 4)
            Assert.Equal(baseImg.Rgba[i], brightImg.Rgba[i]);
    }

    [Fact]
    public void DirectionalShadowWidthDescriptorAndValidationMatchBounds()
    {
        var style = TestStylePlugins.GetStyle(T8cTestHelpers.EndfieldStyleId);
        var baseMode = Assert.Single(style.MaterialModes, m => m.ModeId == "base-image");
        var baseWidthParam = Assert.Single(baseMode.Parameters, p => p.Key == "baseDirectionalShadowWidth");
        Assert.Equal(-4.0, baseWidthParam.MinNumber);
        Assert.Equal(4.0, baseWidthParam.MaxNumber);

        var hrMode = Assert.Single(style.MaterialModes, m => m.ModeId == "highlight-range");
        var hrWidthParam = Assert.Single(hrMode.Parameters, p => p.Key == "highlightRangeDirectionalShadowWidth");
        Assert.Equal(-4.0, hrWidthParam.MinNumber);
        Assert.Equal(4.0, hrWidthParam.MaxNumber);

        var matcap = T8dTestHelpers.EndfieldMatcap(0, 1, 2, coupleEndfieldPalette: true);
        var validHrMin = T8cTestHelpers.EndfieldHighlightRangeBinding(0.5f, 0.5f, Vector3.UnitZ, directionalShadowWidth: -4f);
        Assert.True(T8dTestHelpers.ValidateEndfield([matcap, validHrMin]).IsValid);
        var validHrMax = T8cTestHelpers.EndfieldHighlightRangeBinding(0.5f, 0.5f, Vector3.UnitZ, directionalShadowWidth: 4f);
        Assert.True(T8dTestHelpers.ValidateEndfield([matcap, validHrMax]).IsValid);

        var outOfRangeHr = T8cTestHelpers.EndfieldHighlightRangeBinding(0.5f, 0.5f, Vector3.UnitZ, directionalShadowWidth: -4.01f);
        Assert.False(T8dTestHelpers.ValidateEndfield([matcap, outOfRangeHr]).IsValid);

        var baseMin = new EndfieldBaseImageSpec(Vector3.One, Vector3.One, Vector3.One, Vector3.One,
            DirectionalShadow: new(Vector3.UnitZ, Width: -4f)).ToBinding();
        var palette = new EndfieldPaletteSpec(Vector3.Zero).ToBinding();
        Assert.True(T8dTestHelpers.ValidateEndfield([matcap, palette, baseMin]).IsValid);

        var baseOutOfRange = new EndfieldBaseImageSpec(Vector3.One, Vector3.One, Vector3.One, Vector3.One,
            DirectionalShadow: new(Vector3.UnitZ, Width: -4.01f)).ToBinding();
        Assert.False(T8dTestHelpers.ValidateEndfield([matcap, palette, baseOutOfRange]).IsValid);
        // HighlightRange brightness multipliers must count toward the FP16 adapter domain check.
        var domainMatcap = T8cTestHelpers.EndfieldMatcapBinding(
            0, 1, 2,
            baseColor: new Vector3(16f, 16f, 16f),
            baselineStrength: 1f,
            coupleEndfieldPalette: true);
        var domainPalette = T8cTestHelpers.EndfieldPaletteBinding(
            Vector3.Zero,
            emissionStrength: 32f,
            uniformEmissionBlue: 16f,
            lightInfluence: 0f);
        Assert.True(T8dTestHelpers.ValidateEndfield([domainMatcap, domainPalette]).IsValid);
        var brightHr = T8cTestHelpers.EndfieldHighlightRangeBinding(4f, 4f, Vector3.UnitZ);
        Assert.False(T8dTestHelpers.ValidateEndfield([domainMatcap, domainPalette, brightHr]).IsValid);
    }

    [Fact, Trait("Category", "Gpu")]
    public void IsHairRoleHonorsExplicitRoleAndStylizedOverrideOverMismatchedStylizedRoles()
    {
        using var session = new D3D12FrameSession();
        var efStyle = TestStylePlugins.GetStyle(T8cTestHelpers.EndfieldStyleId);
        var defaultShading = D3D12StylePluginAdapter.ToD3D12StylizedShading(efStyle.DefaultStylizedShading)! with { RimStrength = 0f };
        var bodyTreatment = D3D12StylePluginAdapter.ToD3D12Treatment(efStyle.DefaultRoleTreatments[StyleMaterialRole.Body]);
        var hairTreatment = D3D12StylePluginAdapter.ToD3D12Treatment(efStyle.DefaultRoleTreatments[StyleMaterialRole.Hair]);

        // Explicit Face + StylizedShading with mismatched StylizedRoles=[Hair] must NOT leak Hair striation.
        var faceMap = new D3D12SurfaceStyleMap(
            [T8cTestHelpers.EndfieldStyleId],
            [new(D3D12CharacterMaterialRole.Face, StylizedShading: defaultShading)],
            TestStylePlugins.AllPresetCatalog)
        {
            StylizedRoles = [D3D12CharacterMaterialRole.Hair]
        };
        Assert.False(faceMap.IsHairRole(0));

        // Explicit Body + StylizedShading with mismatched StylizedRoles=[Hair] must NOT treat as Hair.
        var bodyOverrideMap = new D3D12SurfaceStyleMap(
            [T8cTestHelpers.EndfieldStyleId],
            [new(D3D12CharacterMaterialRole.Body, StylizedShading: defaultShading, PmxMaterialTreatment: bodyTreatment)],
            TestStylePlugins.AllPresetCatalog)
        {
            StylizedRoles = [D3D12CharacterMaterialRole.Hair]
        };
        Assert.False(bodyOverrideMap.IsHairRole(0));

        // Explicit Hair + StylizedShading with mismatched StylizedRoles=[Body] retains Hair role.
        var hairMap = new D3D12SurfaceStyleMap(
            [T8cTestHelpers.EndfieldStyleId],
            [new(D3D12CharacterMaterialRole.Hair, StylizedShading: defaultShading, PmxMaterialTreatment: hairTreatment)],
            TestStylePlugins.AllPresetCatalog)
        {
            StylizedRoles = [D3D12CharacterMaterialRole.Body]
        };
        Assert.True(hairMap.IsHairRole(0));

        // Untagged default CharacterMaterials with StylizedRoles=[Hair] still resolves Hair.
        var guessedHairMap = new D3D12SurfaceStyleMap(
            [T8cTestHelpers.EndfieldStyleId],
            null,
            TestStylePlugins.AllPresetCatalog)
        {
            StylizedRoles = [D3D12CharacterMaterialRole.Hair]
        };
        Assert.True(guessedHairMap.IsHairRole(0));

        OriginalFrameScene MakeQuadScene(float uvX)
        {
            var vertices = new SceneVertex[]
            {
                new(new(-0.8f, -0.5f, 0), -Vector3.UnitZ, new(uvX, 0.5f)),
                new(new(0.8f, -0.5f, 0), -Vector3.UnitZ, new(uvX, 0.5f)),
                new(new(0.8f, 0.5f, 0), -Vector3.UnitZ, new(uvX, 0.5f)),
                new(new(-0.8f, 0.5f, 0), -Vector3.UnitZ, new(uvX, 0.5f)),
            };
            var scene = new SceneSnapshot(
                vertices,
                [0, 2, 1, 0, 3, 2],
                [new("mat", 0, 6, new(0.8f, 0.8f, 0.8f, 1f), Vector3.Zero, Vector3.Zero, 1)],
                camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
                lightDirection: -Vector3.UnitZ);
            return new(
                new(scene, [new(Vector3.One, DoubleSided: true)], new(new(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero) {
                    ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                        LightingFeedback: new(ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
                            RimStrength: 0f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, HairAnisotropicSpecularStrength: 0f,
                            EnableToonMultiLightBanding: false),
                        Shadow: new(EnableContactShadow: false)) });
        }

        var faceU0 = Pixel(session.Capture(MakeQuadScene(0f), Width, Height, surfaceStyles: faceMap), Width / 2, Height / 2);
        var faceU1 = Pixel(session.Capture(MakeQuadScene(0.0007854f), Width, Height, surfaceStyles: faceMap), Width / 2, Height / 2);
        Assert.Equal(faceU0, faceU1);

        var hairTrough = Pixel(session.Capture(MakeQuadScene(0f), Width, Height, surfaceStyles: hairMap), Width / 2, Height / 2);
        var hairPeak = Pixel(session.Capture(MakeQuadScene(0.0007854f), Width, Height, surfaceStyles: hairMap), Width / 2, Height / 2);
        Assert.True(hairTrough[0] > hairPeak[0] + 10, $"Expected Hair striation despite StylizedRoles=[Body]: trough={hairTrough[0]} vs peak={hairPeak[0]}");
        // HighlightRange brightness multipliers must count toward the FP16 adapter domain check.
        var domainMatcap = T8cTestHelpers.EndfieldMatcapBinding(
            0, 1, 2,
            baseColor: new Vector3(16f, 16f, 16f),
            baselineStrength: 1f,
            coupleEndfieldPalette: true);
        var domainPalette = T8cTestHelpers.EndfieldPaletteBinding(
            Vector3.Zero,
            emissionStrength: 32f,
            uniformEmissionBlue: 16f,
            lightInfluence: 0f);
        Assert.True(T8dTestHelpers.ValidateEndfield([domainMatcap, domainPalette]).IsValid);
        var brightHr = T8cTestHelpers.EndfieldHighlightRangeBinding(4f, 4f, Vector3.UnitZ);
        Assert.False(T8dTestHelpers.ValidateEndfield([domainMatcap, domainPalette, brightHr]).IsValid);
    }

    [Fact, Trait("Category", "Gpu")]
    public void ZeroShadowStrengthSuppressesPrimarySurfacePostAndBackfaceDarkening()
    {
        using var session = new D3D12FrameSession();
        var efStyle = TestStylePlugins.GetStyle(T8cTestHelpers.EndfieldStyleId);
        var zeroShadow = D3D12StylePluginAdapter.ToD3D12StylizedShading(efStyle.DefaultStylizedShading)! with
        {
            ShadowStrength = 0f,
            RimStrength = 0f,
        };
        var hairTreatment = D3D12StylePluginAdapter.ToD3D12Treatment(efStyle.DefaultRoleTreatments[StyleMaterialRole.Hair]);
        var hairStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Hair,
            StylizedShading: zeroShadow,
            PmxMaterialTreatment: hairTreatment);

        OriginalFrameScene MakeQuadScene(float uvX)
        {
            var vertices = new SceneVertex[]
            {
                new(new(-0.8f, -0.5f, 0), -Vector3.UnitZ, new(uvX, 0.5f)),
                new(new(0.8f, -0.5f, 0), -Vector3.UnitZ, new(uvX, 0.5f)),
                new(new(0.8f, 0.5f, 0), -Vector3.UnitZ, new(uvX, 0.5f)),
                new(new(-0.8f, 0.5f, 0), -Vector3.UnitZ, new(uvX, 0.5f)),
            };
            var scene = new SceneSnapshot(
                vertices,
                [0, 2, 1, 0, 3, 2],
                [new("hair", 0, 6, new(0.8f, 0.8f, 0.8f, 1f), Vector3.Zero, Vector3.Zero, 1)],
                camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
                lightDirection: -Vector3.UnitZ);
            return new(
                new(scene, [new(Vector3.One, DoubleSided: true)], new(new(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero) {
                    ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                        LightingFeedback: new(ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
                            RimStrength: 0f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, HairAnisotropicSpecularStrength: 0f,
                            EnableToonMultiLightBanding: false),
                        Shadow: new(EnableContactShadow: false)) });
        }

        // Intentional guard contract: StylizedShadeParams.x <= 0 bypasses MdaStylePrimarySurfacePost & backface darkening.
        var map = T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [hairStyle]);
        byte[] pZeroUv = Pixel(session.Capture(MakeQuadScene(0f), Width, Height, surfaceStyles: map), Width / 2, Height / 2);
        byte[] pWaveUv = Pixel(session.Capture(MakeQuadScene(0.0007854f), Width, Height, surfaceStyles: map), Width / 2, Height / 2);
        Assert.Equal(255, pZeroUv[3]);
        Assert.Equal(255, pWaveUv[3]);
        Assert.Equal(pZeroUv, pWaveUv);

        // Derivative AA check: close-up UV span (0..0.008 over 129px -> ~0.04 cycles/px) keeps visible striation,
        // while high-frequency UV span (0..2 over 129px -> ~9.9 cycles/px) collapses cleanly to mean attenuation.
        OriginalFrameScene MakeHairSpanQuad(float uvMax)
        {
            var vertices = new SceneVertex[]
            {
                new(new(-0.8f, -0.5f, 0), -Vector3.UnitZ, new(0f, 0.5f)),
                new(new(0.8f, -0.5f, 0), -Vector3.UnitZ, new(uvMax, 0.5f)),
                new(new(0.8f, 0.5f, 0), -Vector3.UnitZ, new(uvMax, 0.5f)),
                new(new(-0.8f, 0.5f, 0), -Vector3.UnitZ, new(0f, 0.5f)),
            };
            var scene = new SceneSnapshot(
                vertices,
                [0, 2, 1, 0, 3, 2],
                [new("hair", 0, 6, new(0.8f, 0.8f, 0.8f, 1f), Vector3.Zero, Vector3.Zero, 1)],
                camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 20),
                lightDirection: -Vector3.UnitZ);
            return new(
                new(scene, [new(Vector3.One, DoubleSided: true)], new(new(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
                options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero) {
                    ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                        LightingFeedback: new(ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
                            RimStrength: 0f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, HairAnisotropicSpecularStrength: 0f,
                            EnableToonMultiLightBanding: false),
                        Shadow: new(EnableContactShadow: false)) });
        }

        var enabledHairStyle = new D3D12CharacterMaterialStyle(
            D3D12CharacterMaterialRole.Hair,
            StylizedShading: efStyle.DefaultStylizedShading is { } defShading
                ? D3D12StylePluginAdapter.ToD3D12StylizedShading(defShading)! with { RimStrength = 0f }
                : throw new InvalidOperationException(),
            PmxMaterialTreatment: hairTreatment);
        var activeHairMap = T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId], [enabledHairStyle]);
        var closeCapture = session.Capture(MakeHairSpanQuad(0.008f), Width, Height, surfaceStyles: activeHairMap);
        var farCapture = session.Capture(MakeHairSpanQuad(2.0f), Width, Height, surfaceStyles: activeHairMap);
        var (closeDiff, closePairs) = MeanAdjacentHorizontalLumaDiff(closeCapture.Rgba, 44, 36, 84, 60);
        var (farDiff, farPairs) = MeanAdjacentHorizontalLumaDiff(farCapture.Rgba, 44, 36, 84, 60);
        Assert.True(closePairs >= 480, $"Expected opaque pixels in closeCapture, got {closePairs} pairs.");
        Assert.True(farPairs >= 480, $"Expected opaque pixels in farCapture, got {farPairs} pairs.");
        Assert.True(closeDiff > 1.5, $"Close-up hair UV span should retain striation, diff={closeDiff:F3}.");
        Assert.True(farDiff < 0.2, $"Sub-pixel hair striation must fade smoothly to mean, diff={farDiff:F3}.");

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
                new(new(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: Vector4.Zero) {
                ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: new(ChromaticAmbientTintStrength: 0f, AmbientFloorConvergence: 0f, DarkSceneAmbientFloor: 0f,
                        RimStrength: 0f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, HairAnisotropicSpecularStrength: 0f,
                        EnableToonMultiLightBanding: false),
                    Shadow: new(EnableContactShadow: false)) });
        var fbRendered = session.Capture(fbFrame, Width, Height,
            surfaceStyles: T8cTestHelpers.CreateDirectMap([T8cTestHelpers.EndfieldStyleId, T8cTestHelpers.EndfieldStyleId], [hairStyle, hairStyle]));
        byte[] pFront = Pixel(fbRendered, Width / 2, Height / 3);
        byte[] pBack = Pixel(fbRendered, Width / 2, Height * 2 / 3);
        Assert.Equal(255, pFront[3]);
        Assert.Equal(255, pBack[3]);
        Assert.True(pBack[0] > pFront[0] * 0.85f,
            $"Expected 0.72 backface darkening suppressed when ShadowStrength=0: front={pFront[0]}, back={pBack[0]}");
    }

    private static byte[] Pixel(RenderedFrame frame, int x, int y) => frame.Rgba.AsSpan((y * Width + x) * 4, 4).ToArray();

    private static (double MeanDiff, int OpaquePairs) MeanAdjacentHorizontalLumaDiff(byte[] rgba, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1 - 1; x++)
            {
                int i0 = (y * Width + x) * 4;
                int i1 = i0 + 4;
                if (rgba[i0 + 3] < 250 || rgba[i1 + 3] < 250) continue;
                double l0 = 0.2126 * rgba[i0] + 0.7152 * rgba[i0 + 1] + 0.0722 * rgba[i0 + 2];
                double l1 = 0.2126 * rgba[i1] + 0.7152 * rgba[i1 + 1] + 0.0722 * rgba[i1 + 2];
                sum += Math.Abs(l1 - l0);
                count++;
            }
        }
        return (count == 0 ? 0.0 : sum / count, count);
    }
}
