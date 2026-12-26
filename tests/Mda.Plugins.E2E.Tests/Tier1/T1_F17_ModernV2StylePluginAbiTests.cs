// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F17")]
public sealed class T1_F17_ModernV2StylePluginAbiTests
{
    [Fact]
    public void V2CatalogAndMaterialResolutionNeverCallRetiredShaderCallbacks()
    {
        var style = new V2OnlyStyle();
        var catalog = new D3D12ViewStyleCatalog([style]);
        var resolved = D3D12ViewRenderingStyles.Resolve(
            D3D12GpuHarness.CreateSphereScene(), catalog.ToD3D12PresetCatalog(),
            [new SceneRenderingStyleBinding(Guid.NewGuid(), new RenderingPresetReference(style.StyleId),
                ModelRole.Character, 0, 1, Visible: true)],
            styleCatalog: catalog);

        var draw = resolved.ModernV2PluginStyles!.ResolveMaterial(0, MaterialSemanticRole.Body);
        Assert.NotNull(draw);
        Assert.StartsWith("v2:only-v2:default:", draw.SurfaceShader!.ModuleId, StringComparison.Ordinal);
        Assert.Equal(1, style.ModuleReads);
    }

    private sealed class V2OnlyStyle : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => "only-v2";
        public override LocalizedText DisplayName => LocalizedText.From(StyleId);
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
        public int ModuleReads { get; private set; }

        public override IReadOnlyList<StyleShaderModule> GetShaderModules()
            => throw new InvalidOperationException("Legacy module lookup.");
        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
            => throw new InvalidOperationException("Legacy material lookup.");

        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules()
        {
            ModuleReads++;
            return [new("default", "void MdaV2EvaluateSurface() {}")];
        }

        public StyleV2DrawData BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
            => new("default", new(SemanticRole: semanticRole));
    }

    [Fact]
    public async Task T1_V2_01_AllBundledStylePluginsImplementV2AbiAlongsideV1Compat()
    {
        var starRail = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var wuthering = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var endfield = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");

        foreach (var (style, expectedV1Count, expectedV2Count) in new (IRenderingStyleDefinition Style, int V1, int V2)[]
        {
            (starRail, 5, 6),
            (wuthering, 4, 5),
            (endfield, 17, 18),
        })
        {
            Assert.Equal(expectedV1Count, style.GetShaderModules().Count);
            Assert.True(D3D12V2StylePluginAdapter.SupportsV2(style));

            var v2 = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(style);
            Assert.Equal(StyleShaderAbiVersion.V2, v2.SupportedShaderAbi);

            var v2Modules = v2.GetV2ShaderModules();
            Assert.Equal(expectedV2Count, v2Modules.Count);
            Assert.Contains(v2Modules, static m => m.ModuleId == "default" && m.EntryPoint == StyleV2ShaderAbi.DefaultSurfaceEntryPoint);
            Assert.Contains(v2Modules, static m => m.ModuleId == "face-sdf" && m.Features.HasFlag(StyleV2SurfaceFeatures.FaceSdf));
            Assert.Contains(v2Modules, static m => m.ModuleId == "outline" && m.EntryPoint == StyleV2ShaderAbi.DefaultOutlineColorEntryPoint);

            foreach (var mod in v2Modules)
            {
                Assert.Equal(StyleShaderAbiVersion.V2, mod.AbiVersion);
                Assert.False(string.IsNullOrWhiteSpace(mod.HlslSource));
                // Verify MikkTangentCorners PS barycentric interpolation and RawRadialSeeds are completely eliminated from V2 shader code.
                string codeOnly = StripLineComments(mod.HlslSource);
                Assert.DoesNotContain("MikkTangentCorners", codeOnly, StringComparison.Ordinal);
                Assert.DoesNotContain("MdaTangentCorner", codeOnly, StringComparison.Ordinal);
                Assert.DoesNotContain("RawSeed", codeOnly, StringComparison.Ordinal);
                Assert.DoesNotContain("SV_PrimitiveID", codeOnly, StringComparison.Ordinal);
                Assert.False(mod.GeometryInputs.HasFlag(StyleV2GeometryInputs.RawRadialSeeds));
            }
        }
    }

    [Fact]
    public async Task T1_V2_02_AllBundledStylePluginV2ModulesCompileCleanlyViaDxcSm60()
    {
        using var scope = new E2ETempScope();
        var compiler = new DxcShaderCompiler(cacheDirectory: scope.Subdir("dxc-v2-plugins-cache"));

        var styles = new[]
        {
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail"),
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves"),
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield"),
        };

        int compiledSurfaceModules = 0;
        int compiledOutlineModules = 0;
        var seenUniqueModuleIds = new HashSet<string>(StringComparer.Ordinal);
        var compileWorkItems = new List<StyleShaderCompileItem>();
        int surfaceModuleCount = 0;

        foreach (var rawStyle in styles)
        {
            var v2 = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(rawStyle);
            foreach (var module in v2.GetV2ShaderModules())
            {
                var spec = D3D12V2StylePluginAdapter.ToSurfaceShaderSpec(v2.StyleId, module);
                Assert.True(seenUniqueModuleIds.Add(spec.ModuleId),
                    $"Duplicate unique PSO key '{spec.ModuleId}' across V2 plugins.");

                if (string.Equals(module.EntryPoint, StyleV2ShaderAbi.DefaultOutlineColorEntryPoint, StringComparison.Ordinal))
                {
                    compileWorkItems.Add(new StyleShaderCompileItem(
                        spec,
                        IsOutline: true,
                        SurfaceModuleIndex: -1,
                        HasVertexExtras: false,
                        EntryPoint: ModernV2ShaderAbi.DefaultOutlinePixelEntry));
                }
                else
                {
                    int surfaceModuleIndex = surfaceModuleCount++;
                    compileWorkItems.Add(new StyleShaderCompileItem(
                        spec,
                        IsOutline: false,
                        SurfaceModuleIndex: surfaceModuleIndex,
                        HasVertexExtras: true,
                        EntryPoint: ModernV2ShaderAbi.DefaultPixelEntry));
                    compileWorkItems.Add(new StyleShaderCompileItem(
                        spec,
                        IsOutline: false,
                        SurfaceModuleIndex: surfaceModuleIndex,
                        HasVertexExtras: false,
                        EntryPoint: ModernV2ShaderAbi.DefaultPixelEntry));
                    compileWorkItems.Add(new StyleShaderCompileItem(
                        spec,
                        IsOutline: false,
                        SurfaceModuleIndex: surfaceModuleIndex,
                        HasVertexExtras: true,
                        EntryPoint: ModernV2ShaderAbi.DefaultEyeOverHairEntry));
                }
            }
        }

        int[] surfaceVariantCompletions = new int[surfaceModuleCount];
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
            CancellationToken = TestContext.Current.CancellationToken,
        };

        Parallel.ForEach(compileWorkItems, parallelOptions, item =>
        {
            if (item.IsOutline)
            {
                var outlineResult = ModernV2ShaderAbi.CompilePluginOutlinePixel(
                    compiler,
                    item.Spec,
                    entryPoint: item.EntryPoint);
                Assert.NotEmpty(outlineResult.Dxil);
                Interlocked.Increment(ref compiledOutlineModules);
            }
            else
            {
                var surfaceResult = ModernV2ShaderAbi.CompilePluginPixel(
                    compiler,
                    item.Spec,
                    hasVertexExtras: item.HasVertexExtras,
                    entryPoint: item.EntryPoint);
                Assert.NotEmpty(surfaceResult.Dxil);

                if (Interlocked.Increment(ref surfaceVariantCompletions[item.SurfaceModuleIndex]) == 3)
                {
                    Interlocked.Increment(ref compiledSurfaceModules);
                }
            }
        });

        Assert.Equal(26, compiledSurfaceModules); // StarRail(5) + WutheringWaves(4) + Endfield(2 + 15) = 26
        Assert.Equal(3, compiledOutlineModules);  // StarRail + WutheringWaves + Endfield outline evaluators
    }

    [Fact]
    public async Task T1_V2_03_ViewOutputD3D12BridgeResolvesV2ProvidersAndPreservesMmdNullFastPath()
    {
        var starRail = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var wuthering = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var endfield = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");

        var catalog = new D3D12ViewStyleCatalog([starRail, wuthering, endfield]);
        Assert.True(catalog.HasV2Styles);
        Assert.NotNull(catalog.FindV2Style("star-rail"));
        Assert.NotNull(catalog.FindV2Style("wuthering-waves"));
        Assert.NotNull(catalog.FindV2Style("endfield"));
        Assert.Equal(6, catalog.FindV2ShaderModules("star-rail")!.Count);
        Assert.Equal(5, catalog.FindV2ShaderModules("wuthering-waves")!.Count);
        Assert.Equal(18, catalog.FindV2ShaderModules("endfield")!.Count);

        var presetCatalog = catalog.ToD3D12PresetCatalog();
        var scene = D3D12GpuHarness.CreateSphereScene();
        var objId = new Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

        // Built-in "mmd" must keep ModernV2PluginStyles == null.
        var mmdResult = D3D12ViewRenderingStyles.Resolve(
            scene,
            presetCatalog,
            [new SceneRenderingStyleBinding(objId, new RenderingPresetReference("mmd"), ModelRole.Character, 0, 1, Visible: true)],
            styleCatalog: catalog);
        Assert.Null(mmdResult.ModernV2PluginStyles);
        Assert.Null(D3D12V2StylePluginAdapter.ResolveProvider(mmdResult));

        // Each V2 style plugin resolves a live IModernV2PluginStyleProvider with both surface and outline specs,
        // 80-byte default CB (including perceptual linear ShadowValue + Treatment params), and role-calibrated surface contracts.
        var linearShadowValues = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (string styleId in new[] { "star-rail", "wuthering-waves", "endfield" })
        {
            var resolved = D3D12ViewRenderingStyles.Resolve(
                scene,
                presetCatalog,
                [new SceneRenderingStyleBinding(objId, new RenderingPresetReference(styleId), ModelRole.Character, 0, 1, Visible: true)],
                styleCatalog: catalog);

            var provider = Assert.IsAssignableFrom<IModernV2PluginStyleProvider>(resolved.ModernV2PluginStyles);
            Assert.Same(provider, D3D12V2StylePluginAdapter.ResolveProvider(resolved));

            var bodyDraw = provider.ResolveMaterial(0, MaterialSemanticRole.Body);
            Assert.NotNull(bodyDraw);
            Assert.NotNull(bodyDraw.SurfaceShader);
            Assert.NotNull(bodyDraw.OutlineShader);
            Assert.StartsWith($"v2:{styleId}:default:", bodyDraw.SurfaceShader.ModuleId, StringComparison.Ordinal);
            Assert.StartsWith($"v2:{styleId}:outline:", bodyDraw.OutlineShader.ModuleId, StringComparison.Ordinal);
            Assert.Equal(80, bodyDraw.ConstantBytes.Length);
            Assert.NotNull(bodyDraw.Overrides);
            Assert.True(bodyDraw.Overrides.RimMaskWeight > 0.5f);

            float shadowValueLinear = BinaryPrimitives.ReadSingleLittleEndian(bodyDraw.ConstantBytes.Span.Slice(4, 4));
            float shadeGamma = BinaryPrimitives.ReadSingleLittleEndian(bodyDraw.ConstantBytes.Span.Slice(68, 4));
            Assert.True(shadeGamma > 1.0f, $"Expected Body Treatment ShadeGamma > 1.0 for '{styleId}', got {shadeGamma}.");
            linearShadowValues[styleId] = shadowValueLinear;

            // Face default gets 0.94 ellipsoid Sphere-Normal blend + Hair-on-Face shadow + soft rim + SSAO shield (no over-hair stencil).
            var faceDraw = provider.ResolveMaterial(0, MaterialSemanticRole.Face);
            Assert.NotNull(faceDraw?.Overrides);
            Assert.Equal(MaterialSemanticRole.Face, faceDraw.Overrides.SemanticRole);
            Assert.Equal(1f, faceDraw.Overrides.HairOnFaceShadowReceiveStrength);
            Assert.Equal(0.94f, faceDraw.Overrides.SphereNormalBlendStrength);
            Assert.False(faceDraw.Overrides.EnableEyeOverHairStencil);
            Assert.NotNull(faceDraw.Overrides.RimMaskWeight);
            Assert.InRange(faceDraw.Overrides.RimMaskWeight.Value, 0.1f, 0.5f);
            Assert.Equal(0f, faceDraw.Overrides.SsaoMaskWeight);

            // Eye (opaque eyeball/sclera) NEVER enters Eye-over-Hair stencil and receives 0 Hair-on-Face shadow dirt.
            var eyeDraw = provider.ResolveMaterial(0, MaterialSemanticRole.Eye);
            Assert.NotNull(eyeDraw?.Overrides);
            Assert.Equal(MaterialSemanticRole.Eye, eyeDraw.Overrides.SemanticRole);
            Assert.False(eyeDraw.Overrides.EnableEyeOverHairStencil);
            Assert.Equal(0f, eyeDraw.Overrides.HairOnFaceShadowReceiveStrength);
            Assert.Equal(0f, eyeDraw.Overrides.RimMaskWeight);
            Assert.Equal(0f, eyeDraw.Overrides.SsaoMaskWeight);
            Assert.True(eyeDraw.Overrides.ReactiveMaskWeight >= 0.6f);

            // Eyebrow & Eyelash DO participate in over-hair stencil with 0 Hair-on-Face dirt and SSAO shield.
            foreach (var browOrLash in new[] { MaterialSemanticRole.Eyebrow, MaterialSemanticRole.Eyelash })
            {
                var detailDraw = provider.ResolveMaterial(0, browOrLash);
                Assert.NotNull(detailDraw?.Overrides);
                Assert.Equal(browOrLash, detailDraw.Overrides.SemanticRole);
                Assert.True(detailDraw.Overrides.EnableEyeOverHairStencil);
                Assert.Equal(0f, detailDraw.Overrides.HairOnFaceShadowReceiveStrength);
                Assert.Equal(0f, detailDraw.Overrides.SphereNormalBlendStrength);
                Assert.Equal(0f, detailDraw.Overrides.RimMaskWeight);
                Assert.Equal(0f, detailDraw.Overrides.SsaoMaskWeight);
            }

            // Real PMX brow/lash materials ("眉毛" / "眉睫") map to StyleMaterialRole.Face in D3D12CharacterMaterialRoleGuess;
            // verify all 3 V2 plugins preserve analyzer Eyebrow/Eyelash role rather than overwriting it back to Face.
            var v2Def = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(
                styleId switch
                {
                    "star-rail" => starRail,
                    "wuthering-waves" => wuthering,
                    _ => endfield,
                });
            foreach (var (matName, analyzerRole) in new (string Name, StyleV2SemanticRole Role)[]
            {
                ("眉毛", StyleV2SemanticRole.Eyebrow),
                ("眉睫", StyleV2SemanticRole.Eyelash),
            })
            {
                var faceGuessedCtx = new StyleDrawContext(
                    ObjectId: objId,
                    MaterialIndex: 0,
                    MaterialName: matName,
                    ResolvedRole: StyleMaterialRole.Face,
                    Bindings: [],
                    BaseDiffuseColor: Vector4.One,
                    BaseSpecularColor: Vector3.Zero,
                    BaseSpecularPower: 8f,
                    BaseAmbientColor: new Vector3(0.4f),
                    BaseTextureIndex: -1,
                    SphereTextureIndex: -1,
                    SphereMode: 0,
                    ToonTextureIndex: -1,
                    SubTextureIndex: -1,
                    IsTransparent: false,
                    PrimaryLightDirection: -Vector3.UnitZ,
                    PrimaryLightColor: Vector3.One,
                    CameraPosition: new Vector3(0f, 0f, -3f),
                    StylizedShading: null,
                    Treatment: null,
                    FaceEyeDefaults: null,
                    ResolvedTextures: [],
                    EvaluatedBone: null,
                    StyleGlobalParameters: null);
                var browDraw = v2Def.BuildV2MaterialDrawData(faceGuessedCtx, analyzerRole);
                Assert.NotNull(browDraw?.SurfaceContract);
                Assert.Equal(analyzerRole, browDraw.SurfaceContract.SemanticRole);
                Assert.True(browDraw.SurfaceContract.EnableEyeOverHairStencil,
                    $"Style '{styleId}' must keep EnableEyeOverHairStencil=true for '{matName}' ({analyzerRole}) even when ResolvedRole is Face.");
                Assert.Equal(0f, browDraw.SurfaceContract.HairOnFaceShadowReceiveStrength);
                Assert.Equal(0f, browDraw.SurfaceContract.SphereNormalBlendStrength);
            }

            // Stage receives zero rim weight.
            var stageDraw = provider.ResolveMaterial(0, MaterialSemanticRole.Stage);
            Assert.NotNull(stageDraw?.Overrides);
            Assert.Equal(0f, stageDraw.Overrides.RimMaskWeight);

            // Out-of-range material index returns null safely.
            Assert.Null(provider.ResolveMaterial(99, MaterialSemanticRole.Body));
        }

        // Verify linear-decoded ShadowValue preserves unmistakable style contrast separation:
        // StarRail (~0.20) < WutheringWaves (~0.275) < Endfield (~0.604).
        Assert.InRange(linearShadowValues["star-rail"], 0.17f, 0.23f);
        Assert.InRange(linearShadowValues["wuthering-waves"], 0.24f, 0.31f);
        Assert.InRange(linearShadowValues["endfield"], 0.56f, 0.64f);
        Assert.True(linearShadowValues["star-rail"] < linearShadowValues["wuthering-waves"]);
        Assert.True(linearShadowValues["wuthering-waves"] < linearShadowValues["endfield"] - 0.25f);
    }

    [Fact]
    public async Task T1_V2_04_AllDedicatedModesAndEndfieldNineTextureCompactionProduceValidV2DrawData()
    {
        var starRail = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail"));
        var wuthering = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves"));
        var endfield = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield"));

        static StyleDrawContext MakeContext(StyleMaterialRole role, StyleMaterialBindingData[] bindings, int texCount = 10, int baseTexIndex = 6)
        {
            var resolvedTex = Enumerable.Range(0, texCount)
                .Select(i => new StyleSceneTextureInfo(i, i, 4, 4))
                .ToArray();
            return new StyleDrawContext(
                ObjectId: new Guid("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
                MaterialIndex: 0,
                MaterialName: role.ToString().ToLowerInvariant(),
                ResolvedRole: role,
                Bindings: bindings,
                BaseDiffuseColor: Vector4.One,
                BaseSpecularColor: new Vector3(0.5f),
                BaseSpecularPower: 16f,
                BaseAmbientColor: new Vector3(0.3f),
                BaseTextureIndex: baseTexIndex,
                SphereTextureIndex: -1,
                SphereMode: 0,
                ToonTextureIndex: -1,
                SubTextureIndex: -1,
                IsTransparent: false,
                PrimaryLightDirection: Vector3.Normalize(new(-0.4f, 0.5f, -0.7f)),
                PrimaryLightColor: Vector3.One,
                CameraPosition: new Vector3(0f, 0f, -4f),
                StylizedShading: null,
                Treatment: null,
                FaceEyeDefaults: null,
                ResolvedTextures: resolvedTex,
                EvaluatedBone: null,
                StyleGlobalParameters: null);
        }

        // 1. StarRail dedicated modes: face-sdf, hair, body, lightmap-ramp
        var srFace = starRail.BuildV2MaterialDrawData(
            MakeContext(StyleMaterialRole.Face, [new StyleMaterialBindingData("star-rail", "face-sdf", new Dictionary<string, int> { ["primary"] = 0 })]),
            StyleV2SemanticRole.Face);
        Assert.NotNull(srFace);
        Assert.Equal("face-sdf", srFace.ShaderModuleId);
        Assert.Equal(1f, srFace.SurfaceContract.HairOnFaceShadowReceiveStrength);
        Assert.Equal(0f, srFace.SurfaceContract.SphereNormalBlendStrength);

        var srHair = starRail.BuildV2MaterialDrawData(
            MakeContext(StyleMaterialRole.Hair, [new StyleMaterialBindingData("star-rail", "hair", new Dictionary<string, int> { ["highlight"] = 0, ["shadow"] = 1 })]),
            StyleV2SemanticRole.Hair);
        Assert.Equal("hair", srHair?.ShaderModuleId);

        var srBody = starRail.BuildV2MaterialDrawData(
            MakeContext(StyleMaterialRole.Body, [new StyleMaterialBindingData("star-rail", "body", new Dictionary<string, int> { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 })]),
            StyleV2SemanticRole.Cloth);
        Assert.Equal("body", srBody?.ShaderModuleId);
        Assert.Equal(StyleV2SemanticRole.Cloth, srBody?.SurfaceContract.SemanticRole);

        var srRamp = starRail.BuildV2MaterialDrawData(
            MakeContext(StyleMaterialRole.Body, [new StyleMaterialBindingData("star-rail", "lightmap-ramp", new Dictionary<string, int> { ["lightmap"] = 0, ["warmRamp"] = 1, ["coolRamp"] = 2 })]),
            StyleV2SemanticRole.Body);
        Assert.Equal("lightmap-ramp", srRamp?.ShaderModuleId);
        Assert.Equal(3, srRamp?.TextureBindings?.Count);

        // 2. WutheringWaves dedicated modes: face-sdf, hair, body
        var wwFace = wuthering.BuildV2MaterialDrawData(
            MakeContext(StyleMaterialRole.Face, [new StyleMaterialBindingData("wuthering-waves", "face-sdf", new Dictionary<string, int> { ["primary"] = 0 })]),
            StyleV2SemanticRole.Face);
        Assert.Equal("face-sdf", wwFace?.ShaderModuleId);
        Assert.Equal(1f, wwFace?.SurfaceContract.HairOnFaceShadowReceiveStrength);

        var wwHair = wuthering.BuildV2MaterialDrawData(
            MakeContext(StyleMaterialRole.Hair, [new StyleMaterialBindingData("wuthering-waves", "hair", new Dictionary<string, int> { ["highlight"] = 0, ["shadow"] = 1 })]),
            StyleV2SemanticRole.Hair);
        Assert.Equal("hair", wwHair?.ShaderModuleId);

        var wwBody = wuthering.BuildV2MaterialDrawData(
            MakeContext(StyleMaterialRole.Body, [new StyleMaterialBindingData("wuthering-waves", "body", new Dictionary<string, int> { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 })]),
            StyleV2SemanticRole.Metal);
        Assert.Equal("body", wwBody?.ShaderModuleId);
        Assert.Equal(StyleV2SemanticRole.Metal, wwBody?.SurfaceContract.SemanticRole);

        // 3. Endfield FaceSDF + full 9-texture composable stack (verifies <= 8 bindless slots via diffuse aliasing & dedup!)
        var efFace = endfield.BuildV2MaterialDrawData(
            MakeContext(StyleMaterialRole.Face, [new StyleMaterialBindingData("endfield", "face-sdf", new Dictionary<string, int> { ["primary"] = 0, ["secondary"] = 1 })]),
            StyleV2SemanticRole.Face);
        Assert.Equal("face-sdf", efFace?.ShaderModuleId);
        Assert.Equal(1f, efFace?.SurfaceContract.HairOnFaceShadowReceiveStrength);

        var efAll9 = endfield.BuildV2MaterialDrawData(
            MakeContext(
                StyleMaterialRole.Body,
                [
                    new StyleMaterialBindingData("endfield", "hair", new Dictionary<string, int> { ["texture"] = 0 }),
                    new StyleMaterialBindingData("endfield", "rim", NumberValues: new Dictionary<string, double> { ["edgeStrength"] = 0.5 }),
                    new StyleMaterialBindingData("endfield", "matcap", new Dictionary<string, int> { ["normal"] = 1, ["p"] = 2, ["matcap"] = 3 }),
                    new StyleMaterialBindingData("endfield", "palette", new Dictionary<string, int> { ["paletteEmission"] = 4, ["paletteReceivedLight"] = 5 },
                        NumberValues: new Dictionary<string, double> { ["paletteEmissionStrength"] = 0.5, ["paletteLightInfluence"] = 0.75 },
                        StringValues: new Dictionary<string, string> { ["paletteEmissionInputMode"] = "Texture", ["paletteReceivedLightInputMode"] = "Texture" }),
                    new StyleMaterialBindingData("endfield", "base-image", new Dictionary<string, int> { ["baseImage"] = 6, ["baseImageDetail"] = 7, ["baseImageShadow"] = 8 },
                        StringValues: new Dictionary<string, string> { ["baseInputMode"] = "Texture", ["baseEncoding"] = "SrgbRgb", ["detailInputMode"] = "Texture", ["shadowInputMode"] = "Texture" }),
                ],
                texCount: 9,
                baseTexIndex: 6),
            StyleV2SemanticRole.Body);
        Assert.NotNull(efAll9);
        Assert.Equal("hair-rim-matcap-palette-base", efAll9.ShaderModuleId);
        Assert.Equal(400, efAll9.ConstantBufferData.Length);
        Assert.NotNull(efAll9.TextureBindings);
        Assert.InRange(efAll9.TextureBindings.Count, 1, D3D12V2StylePluginAdapter.MaxPluginTextureSlots);
        Assert.All(efAll9.TextureBindings, static tb => Assert.InRange(tb.SlotIndex, 0, D3D12V2StylePluginAdapter.MaxPluginTextureSlots - 1));

        // Verify adapter converts cleanly to ModernV2PluginMaterialDrawData without throwing.
        var efCatalog = new D3D12ViewStyleCatalog([endfield]);
        var efSpecMap = efCatalog.FindV2ShaderModules("endfield")!
            .Where(static kv => kv.Value.EntryPoint == StyleV2ShaderAbi.DefaultSurfaceEntryPoint)
            .ToDictionary(static kv => kv.Key, kv => D3D12V2StylePluginAdapter.ToSurfaceShaderSpec("endfield", kv.Value), StringComparer.Ordinal);
        var gpuDraw = D3D12V2StylePluginAdapter.ToMaterialDrawData("endfield", efAll9, efSpecMap);
        Assert.NotNull(gpuDraw.SurfaceShader);
        Assert.NotNull(gpuDraw.Textures);
        Assert.Equal(8, gpuDraw.Textures.Count);
    }

    private readonly record struct StyleShaderCompileItem(
        ModernV2PluginSurfaceShaderSpec Spec,
        bool IsOutline,
        int SurfaceModuleIndex,
        bool HasVertexExtras,
        string EntryPoint);

    private static string StripLineComments(string hlsl)
        => string.Join('\n', hlsl.Split('\n').Select(static line =>
        {
            int idx = line.IndexOf("//", StringComparison.Ordinal);
            return idx >= 0 ? line[..idx] : line;
        }));
}
