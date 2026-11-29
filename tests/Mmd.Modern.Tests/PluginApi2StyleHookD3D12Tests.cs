using System.Numerics;
using System.Reflection;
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
public sealed class PluginApi2StyleHookD3D12Tests
{
    [Fact]
    public void ArchitectureNeutrality_RenderingD3D12HasNoPluginContractDependencies()
    {
        var d3d12Asm = typeof(D3D12FrameSession).Assembly;
        var refs = d3d12Asm.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.DoesNotContain(refs, name => name is not null && (name.StartsWith("Mmd.Modern.Plugins", StringComparison.Ordinal) || name.StartsWith("Mmd.Modern.App", StringComparison.Ordinal)));

        foreach (var type in d3d12Asm.GetExportedTypes())
        {
            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                AssertNotPluginNamespace(prop.PropertyType);
            }
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                AssertNotPluginNamespace(method.ReturnType);
                foreach (var p in method.GetParameters())
                    AssertNotPluginNamespace(p.ParameterType);
            }
            foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (var p in ctor.GetParameters())
                    AssertNotPluginNamespace(p.ParameterType);
            }
        }

        static void AssertNotPluginNamespace(Type t)
        {
            Assert.False(t.Namespace?.StartsWith("Mmd.Modern.Plugins", StringComparison.Ordinal) == true,
                $"Public D3D12 API exposes forbidden plugin type {t.FullName}.");
        }
    }

    [Fact]
    public void MinimalRenderingStyleDefinitionBase_PassesD3D12ValidationWithInheritedDefaults()
    {
        var minimal = new MinimalInheritedStyle();
        var reg = D3D12StylePluginAdapter.ToRegistration(minimal);
        Assert.Equal(0f, reg.DefaultStylizedShading!.Contrast);
        var catalog = new D3D12ViewStyleCatalog([minimal]);
        Assert.True(catalog.ToD3D12PresetCatalog().Find(minimal.StyleId).IsAvailable);
    }

    private sealed class MinimalInheritedStyle : RenderingStyleDefinitionBase
    {
        public override string StyleId => "minimal-inherited-defaults";
        public override LocalizedText DisplayName { get; } = LocalizedText.From("Minimal Inherited");
    }

    [Fact]
    public void HookMaskParity_IncludesBits13Through16AcrossD3D12AndContracts()
    {
        StyleShaderHookMask[] contractHooks =
        [
            StyleShaderHookMask.VertexDeform,
            StyleShaderHookMask.VertexCustomData,
            StyleShaderHookMask.OutlineVertex,
            StyleShaderHookMask.OutlineColor,
        ];
        D3D12StyleShaderHookMask[] d3dHooks =
        [
            D3D12StyleShaderHookMask.VertexDeform,
            D3D12StyleShaderHookMask.VertexCustomData,
            D3D12StyleShaderHookMask.OutlineVertex,
            D3D12StyleShaderHookMask.OutlineColor,
        ];

        for (int i = 0; i < contractHooks.Length; i++)
        {
            Assert.Equal((int)d3dHooks[i], (int)contractHooks[i]);
            Assert.Equal(d3dHooks[i], D3D12StylePluginAdapter.ToD3D12HookMask(contractHooks[i]));
            Assert.Equal(contractHooks[i], D3D12StylePluginAdapter.ToContractHookMask(d3dHooks[i]));

            var mod = new D3D12PluginShaderModule("hook-val", "float MdaNoop() { return 0; }", d3dHooks[i]);
            mod.Validate();

            var emptyMod = new D3D12PluginShaderModule("hook-empty", "", d3dHooks[i]);
            Assert.Throws<ArgumentException>(() => emptyMod.Validate());
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public void VertexDeformAndCustomData_Space2InVsShiftsGeometryAndPassesInterpolantsToPs()
    {
        const string hlsl = """
            cbuffer VsTestParams : register(b0, space2) {
                float4 OffsetAndColor; // xyz=offset, w=unused
            };
            #ifdef MDA_STYLE_TARGET_VS
            void MdaStyleVertexDeform(inout Input v) {
                v.Position += OffsetAndColor.xyz;
            }
            void MdaStyleVertexCustomData(Input v, inout SurfaceOutput o) {
                o.MdaCustom0 = float4(0.0, 1.0, 0.25, 1.0);
                o.MdaCustom1 = float4(1.0, 0.0, 0.0, 1.0);
            }
            #endif
            #ifdef MDA_STYLE_TARGET_PS
            float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color) {
                return float4(v.MdaCustom0.rgb, 1.0);
            }
            #endif
            """;

        var module = new D3D12PluginShaderModule(
            "vs-deform-custom",
            hlsl,
            D3D12StyleShaderHookMask.VertexDeform
            | D3D12StyleShaderHookMask.VertexCustomData
            | D3D12StyleShaderHookMask.FinalEntryPost);
        var reg = new D3D12PluginStyleRegistration("vs-test-style", "VS Test Style",
            ShaderModules: new Dictionary<string, D3D12PluginShaderModule> { [module.ModuleId] = module });

        var cbBytes = new byte[16];
        BitConverter.TryWriteBytes(cbBytes.AsSpan(0, 4), 2.5f); // shift quad right by +2.5 in world X (out of original [-0.5, 0.5] view or visibly shifted)
        var drawData = new D3D12PluginDrawData("vs-deform-custom", ConstantBufferData: cbBytes);

        var styleMap = new D3D12SurfaceStyleMap(
            ["vs-test-style"],
            characterMaterials: [new D3D12CharacterMaterialStyle(PluginDraw: drawData)],
            registeredStyles: [reg]);

        using var session = new D3D12FrameSession();
        var frame = SmallQuadFrame(halfExtent: 0.6f);
        var baseline = session.Capture(frame, 64, 64);

        // Shift by +1.2 in X: at center (32, 32) baseline has quad, shifted has moved off center.
        var shiftedCb = new byte[16];
        BitConverter.TryWriteBytes(shiftedCb.AsSpan(0, 4), 1.2f);
        var shiftedMap = new D3D12SurfaceStyleMap(
            ["vs-test-style"],
            characterMaterials: [new D3D12CharacterMaterialStyle(PluginDraw: new D3D12PluginDrawData("vs-deform-custom", ConstantBufferData: shiftedCb))],
            registeredStyles: [reg]);
        var shifted = session.Capture(frame, 64, 64, surfaceStyles: shiftedMap);

        // Unshifted custom data check (0 shift): center pixel should be custom green (0, 255, ~64, 255).
        var zeroCb = new byte[16];
        var unshiftedMap = new D3D12SurfaceStyleMap(
            ["vs-test-style"],
            characterMaterials: [new D3D12CharacterMaterialStyle(PluginDraw: new D3D12PluginDrawData("vs-deform-custom", ConstantBufferData: zeroCb))],
            registeredStyles: [reg]);
        var customColor = session.Capture(frame, 64, 64, surfaceStyles: unshiftedMap);

        int centerIdx = (32 * 64 + 32) * 4;
        Assert.InRange(customColor.Rgba[centerIdx + 0], 0, 2);
        Assert.InRange(customColor.Rgba[centerIdx + 1], 253, 255);
        Assert.InRange(customColor.Rgba[centerIdx + 2], 60, 68);
        Assert.NotEqual(customColor.Rgba, shifted.Rgba);
        Assert.NotEqual(baseline.Rgba, customColor.Rgba);
    }

    [Fact, Trait("Category", "Gpu")]
    public void PsOnlyStyleAndMmdBaseline_TriggerZeroExtraVertexShaderCompilation()
    {
        var psOnlyMod = new D3D12PluginShaderModule(
            "ps-only-mod",
            "float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color) { return float4(1, 0, 0, color.a); }",
            D3D12StyleShaderHookMask.FinalEntryPost);
        var reg = new D3D12PluginStyleRegistration("ps-only-style", "PS Only Style",
            ShaderModules: new Dictionary<string, D3D12PluginShaderModule> { [psOnlyMod.ModuleId] = psOnlyMod });

        byte[] defaultVs = D3D12StyleShaderAssembler.CompileVertex(
            D3D12StyleShaderAssembler.DefaultStylizedHostModule,
            D3D12StyleGeometryRequirements.None, nativeLights: false, gi: false, subTexture: false);
        byte[] psOnlyVs = D3D12StyleShaderAssembler.CompileVertex(
            "ps-only-style", psOnlyMod, psOnlyMod.EffectiveHooks, D3D12StyleGeometryRequirements.None,
            nativeLights: false, gi: false, subTexture: false);

        // PS-only style shares exact cached vertex bytecode with default.
        Assert.Equal(defaultVs, psOnlyVs);

        using var session = new D3D12FrameSession();
        var frame = SmallQuadFrame(halfExtent: 0.6f);
        var mmdBase = session.Capture(frame, 48, 48);
        var mmdWarm = session.Capture(frame, 48, 48);
        Assert.Equal(mmdBase.Rgba, mmdWarm.Rgba);

        var psMap = new D3D12SurfaceStyleMap(["ps-only-style"],
            characterMaterials: [new D3D12CharacterMaterialStyle(PluginDraw: new D3D12PluginDrawData("ps-only-mod"))],
            registeredStyles: [reg]);
        var styled = session.Capture(frame, 48, 48, surfaceStyles: psMap);
        int c = (24 * 48 + 24) * 4;
        Assert.Equal(255, styled.Rgba[c + 0]);
        Assert.Equal(0, styled.Rgba[c + 1]);
    }

    [Fact, Trait("Category", "Gpu")]
    public void OutlineHooks_CharacterAndOriginalOutlines_ModifyOutlinePixelsAndPreserveFastPathWhenOff()
    {
        const string outlineHlsl = """
            cbuffer OutlineParams : register(b0, space2) {
                float4 TintColor;
            };
            #ifdef MDA_STYLE_TARGET_OUTLINE_VS
            void MdaStyleOutlineVertex(MdaOutlineVertexInput ov, inout float3 position) {
                position += ov.Normal * 0.15;
            }
            #endif
            #ifdef MDA_STYLE_TARGET_OUTLINE_PS
            float4 MdaStyleOutlineColor(SurfaceOutput v, float4 outlineColor) {
                return float4(TintColor.rgb, 1.0);
            }
            #endif
            """;

        var module = new D3D12PluginShaderModule(
            "outline-hook-mod",
            outlineHlsl,
            D3D12StyleShaderHookMask.OutlineVertex | D3D12StyleShaderHookMask.OutlineColor);
        var reg = new D3D12PluginStyleRegistration("outline-hook-style", "Outline Hook Style",
            ShaderModules: new Dictionary<string, D3D12PluginShaderModule> { [module.ModuleId] = module });

        var cb = new byte[16];
        BitConverter.TryWriteBytes(cb.AsSpan(0, 4), 0f);
        BitConverter.TryWriteBytes(cb.AsSpan(4, 4), 1f);
        BitConverter.TryWriteBytes(cb.AsSpan(8, 4), 0f);
        BitConverter.TryWriteBytes(cb.AsSpan(12, 4), 1f);
        var draw = new D3D12PluginDrawData("outline-hook-mod", ConstantBufferData: cb);

        using var session = new D3D12FrameSession();

        // 1. Original outline hook path
        var origFrame = QuadWithOutlineFrame(characterOutline: false);
        var origBase = session.Capture(origFrame, 64, 64);
        var origStyledMap = new D3D12SurfaceStyleMap(["outline-hook-style"],
            characterMaterials: [new D3D12CharacterMaterialStyle(PluginDraw: draw)],
            registeredStyles: [reg]);
        var origHooked = session.Capture(origFrame, 64, 64, surfaceStyles: origStyledMap);
        Assert.NotEqual(origBase.Rgba, origHooked.Rgba);

        // 2. Character outline hook path
        var charFrame = QuadWithOutlineFrame(characterOutline: true);
        var charBase = session.Capture(charFrame, 64, 64);
        var charHooked = session.Capture(charFrame, 64, 64, surfaceStyles: origStyledMap);
        Assert.NotEqual(charBase.Rgba, charHooked.Rgba);

        // 3. PathTracing ToonHybrid RecordOutlineOnly with OutlineColor + space2
        var ptOptions = PathTracingOptions.Default with { ShadingMode = PathTracingShadingMode.ToonHybrid, SamplesPerFrame = 2, MaxAccumulatedFrames = 2 };
        var ptFrame = new OriginalFrameScene(
            origFrame.Surface,
            origFrame.Outline,
            origFrame.OutlineOptions,
            origFrame.Options! with { PipelineMode = RenderPipelineMode.PathTracing, PathTracing = ptOptions },
            origFrame.Materials);
        var ptBase = session.Capture(ptFrame, 64, 64);
        var ptHooked = session.Capture(ptFrame, 64, 64, surfaceStyles: origStyledMap);
        Assert.NotEqual(ptBase.Rgba, ptHooked.Rgba);
    }

    [Fact, Trait("Category", "Gpu")]
    public void CombinedSurfaceAndOutlineModule_CompilesOriginalAndCharacterOutlinesAndRendersBothOnGpu()
    {
        const string combinedHlsl = """
            cbuffer CombinedStyleParams : register(b0, space2) {
                float4 SurfaceAndOutlineParams; // x=surface X deform, y=outline expand, z=unused, w=outline green
            };
            #ifdef MDA_STYLE_TARGET_VS
            void MdaStyleVertexDeform(inout Input v) {
                v.Position.x += SurfaceAndOutlineParams.x;
            }
            void MdaStyleVertexCustomData(Input v, inout SurfaceOutput o) {
                o.MdaCustom0 = float4(0.15, 0.75, 0.25, 1.0);
                o.MdaCustom1 = float4(0.0, 0.0, 0.0, 1.0);
            }
            #endif
            #ifdef MDA_STYLE_TARGET_PS
            float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color) {
                float3 tex = DiffuseMap.Sample(SelectedSampler, v.Uv).rgb;
                float3 sky = MdaSampleSkyDiffuse(normalize(v.Normal));
                return float4(saturate(v.MdaCustom0.rgb * tex + sky), color.a);
            }
            #endif
            #ifdef MDA_STYLE_TARGET_OUTLINE_VS
            void MdaStyleOutlineVertex(MdaOutlineVertexInput ov, inout float3 position) {
                position += ov.Normal * SurfaceAndOutlineParams.y;
            }
            #endif
            #ifdef MDA_STYLE_TARGET_OUTLINE_PS
            float4 MdaStyleOutlineColor(SurfaceOutput v, float4 outlineColor) {
                return float4(0.0, SurfaceAndOutlineParams.w, 1.0, 1.0);
            }
            #endif
            """;

        var combinedHooks = D3D12StyleShaderHookMask.VertexDeform
            | D3D12StyleShaderHookMask.VertexCustomData
            | D3D12StyleShaderHookMask.FinalEntryPost
            | D3D12StyleShaderHookMask.OutlineVertex
            | D3D12StyleShaderHookMask.OutlineColor;
        var module = new D3D12PluginShaderModule("combined-surface-outline", combinedHlsl, combinedHooks);
        var reg = new D3D12PluginStyleRegistration("combined-style", "Combined Surface & Outline Style",
            ShaderModules: new Dictionary<string, D3D12PluginShaderModule> { [module.ModuleId] = module });

        // Both OriginalOutline and CharacterOutline must compile cleanly on the single combined module.
        var (origVs, origPs) = D3D12StyleShaderAssembler.CompileOriginalOutline(
            "combined-style", module, module.EffectiveHooks, D3D12StyleGeometryRequirements.None);
        Assert.NotEmpty(origVs);
        Assert.NotEmpty(origPs);

        var (charVs, charPs) = D3D12StyleShaderAssembler.CompileCharacterOutline(
            "combined-style", module, module.EffectiveHooks, D3D12StyleGeometryRequirements.None,
            subTexture: false, skyEnvironment: true);
        Assert.NotEmpty(charVs);
        Assert.NotEmpty(charPs);

        var cb = new byte[16];
        BitConverter.TryWriteBytes(cb.AsSpan(0, 4), 0f);
        BitConverter.TryWriteBytes(cb.AsSpan(4, 4), 0.15f);
        BitConverter.TryWriteBytes(cb.AsSpan(12, 4), 1f);
        var styleMap = new D3D12SurfaceStyleMap(["combined-style"],
            characterMaterials: [new D3D12CharacterMaterialStyle(PluginDraw: new D3D12PluginDrawData(module.ModuleId, ConstantBufferData: cb))],
            registeredStyles: [reg]);

        var shiftedCb = new byte[16];
        BitConverter.TryWriteBytes(shiftedCb.AsSpan(0, 4), 2.5f);
        BitConverter.TryWriteBytes(shiftedCb.AsSpan(4, 4), 0.15f);
        BitConverter.TryWriteBytes(shiftedCb.AsSpan(12, 4), 1f);
        var shiftedMap = new D3D12SurfaceStyleMap(["combined-style"],
            characterMaterials: [new D3D12CharacterMaterialStyle(PluginDraw: new D3D12PluginDrawData(module.ModuleId, ConstantBufferData: shiftedCb))],
            registeredStyles: [reg]);

        byte[] redEq = [255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255];
        var sky = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: "combined-red-sky",
            SourceKind: D3D12SkyEnvironmentSourceKind.Equirectangular,
            EquirectangularTexture: new("combined-red-tex", 2, 2, D3D12PluginTexturePixelFormat.Rgba8Unorm, redEq),
            Intensity: 1.5f,
            AllowCharacterDiffuseAmbient: true,
            RenderBackground: false,
            MaterialRoles: [D3D12SkyMaterialRole.Character]);

        using var session = new D3D12FrameSession();
        int centerIdx = (32 * 64 + 32) * 4;

        // 1. OriginalOutline path (front surface at z=0, back outline at z=0.25 so surface occludes center and outline borders edge)
        var origFrame = FrontSurfaceAndBackOutlineFrame(characterOutline: false);
        var origBase = session.Capture(origFrame, 64, 64);
        var origCombined = session.Capture(origFrame, 64, 64, surfaceStyles: styleMap);
        var origWithSky = session.Capture(origFrame, 64, 64, surfaceStyles: styleMap, skyEnvironment: sky);
        var origShifted = session.Capture(origFrame, 64, 64, surfaceStyles: shiftedMap);

        Assert.InRange(origCombined.Rgba[centerIdx + 0], 32, 44);
        Assert.InRange(origCombined.Rgba[centerIdx + 1], 186, 198);
        Assert.InRange(origCombined.Rgba[centerIdx + 2], 58, 70);
        Assert.True(origWithSky.Rgba[centerIdx + 0] > origCombined.Rgba[centerIdx + 0] + 80,
            $"Sky diffuse should boost red channel on combined surface: noSkyR={origCombined.Rgba[centerIdx + 0]}, skyR={origWithSky.Rgba[centerIdx + 0]}");
        Assert.NotEqual(origCombined.Rgba, origShifted.Rgba);
        Assert.NotEqual(origBase.Rgba, origCombined.Rgba);
        Assert.True(CountCyanOutlinePixels(origCombined.Rgba) > 0, "OriginalOutline combined module produced no cyan outline pixels.");
        Assert.Equal(0, CountCyanOutlinePixels(origBase.Rgba));

        // 2. CharacterOutline path
        var charFrame = FrontSurfaceAndBackOutlineFrame(characterOutline: true);
        var charBase = session.Capture(charFrame, 64, 64);
        var charCombined = session.Capture(charFrame, 64, 64, surfaceStyles: styleMap, skyEnvironment: sky);
        Assert.NotEqual(charBase.Rgba, charCombined.Rgba);
        Assert.True(charCombined.Rgba[centerIdx + 0] > 120);
        Assert.True(CountCyanOutlinePixels(charCombined.Rgba) > 0, "CharacterOutline combined module produced no cyan outline pixels.");

        static int CountCyanOutlinePixels(byte[] rgba)
        {
            int count = 0;
            for (int i = 0; i < rgba.Length; i += 4)
            {
                if (rgba[i + 0] < 20 && rgba[i + 1] > 230 && rgba[i + 2] > 230)
                    count++;
            }
            return count;
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task StyleGlobalParameters_ViewRendererUpdateRecomputesResolvedParameters()
    {
        var style = new GlobalParamTestStyle();
        var viewCatalog = new D3D12ViewStyleCatalog([style]);
        var objectId = Guid.NewGuid();
        var frame = SmallQuadFrame(halfExtent: 0.6f);
        var binding = new SceneRenderingStyleBinding(objectId, new(style.StyleId), ModelRole.Character, 0, 1, true);

        var global1 = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            [style.StyleId] = new(style.StyleId, "default", NumberValues: new Dictionary<string, double> { ["k"] = 0.2 }),
        };
        var global2 = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            [style.StyleId] = new(style.StyleId, "default", NumberValues: new Dictionary<string, double> { ["k"] = 0.85 }),
        };

        var effectivePresets = D3D12ViewRenderingStyles.MergePresetCatalog(D3D12StylePresetCatalog.BuiltIn, viewCatalog);
        var cache = new D3D12ViewRenderingStylesCache(
            effectivePresets,
            [],
            [],
            [],
            viewCatalog,
            global1);
        var resolved1 = cache.Resolve(frame, [binding]);
        float cb1 = BitConverter.ToSingle(resolved1.SurfaceStyles.GetPluginDraw(0)!.ConstantBufferData.Span[..4]);
        Assert.Equal(0.2f, cb1, 3);

        cache.UpdateStyleGlobalParameters(global2);
        var resolved2 = cache.Resolve(frame, [binding]);
        float cb2 = BitConverter.ToSingle(resolved2.SurfaceStyles.GetPluginDraw(0)!.ConstantBufferData.Span[..4]);
        Assert.Equal(0.85f, cb2, 3);

        await using var renderer = new D3D12ViewRenderer(
            new ViewRenderRequest(64, 64),
            styleCatalog: viewCatalog,
            styleGlobalParameters: global1);

        var sample = new OfflineFramePlan(64, 64, new(30), 0, 1).GetSample(0);
        var offline = new OfflineFrame(sample, 64, 64, frame, null, null, null)
        {
            RenderingStyles = [binding],
        };

        int center = (32 * 64 + 32) * 4;
        using var img1 = await renderer.CaptureAsync(offline, TestContext.Current.CancellationToken);
        Assert.InRange(img1.Pixels.Span[center + 0], 45, 58);

        await renderer.UpdateStyleGlobalParametersAsync(global2, TestContext.Current.CancellationToken);
        using var img2 = await renderer.CaptureAsync(offline, TestContext.Current.CancellationToken);
        Assert.InRange(img2.Pixels.Span[center + 0], 210, 224);
        Assert.NotEqual(img1.Pixels.ToArray(), img2.Pixels.ToArray());
    }

    private sealed class GlobalParamTestStyle : RenderingStyleDefinitionBase
    {
        public override string StyleId => "global-param-test";
        public override LocalizedText DisplayName => new("Global Param Test");
        public override StyleStylizedShadingParameters DefaultStylizedShading => base.DefaultStylizedShading with { Contrast = 0f };

        public override IReadOnlyList<StyleShaderModule> GetShaderModules() =>
        [
            new(
                "main",
                """
                cbuffer GlobalTestParams : register(b0, space2) {
                    float4 ColorParam;
                };
                float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color) {
                    return float4(ColorParam.rgb, 1.0);
                }
                """,
                StyleShaderHookMask.FinalEntryPost),
        ];

        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
        {
            float k = 0f;
            if (context.StyleGlobalParameters?.NumberValues is { } nums && nums.TryGetValue("k", out double v))
                k = (float)v;
            var cb = new byte[16];
            BitConverter.TryWriteBytes(cb.AsSpan(0, 4), k);
            BitConverter.TryWriteBytes(cb.AsSpan(12, 4), 1f);
            return new StyleDrawData("main", ConstantBufferData: cb);
        }
    }

    private static OriginalFrameScene SmallQuadFrame(float halfExtent)
    {
        SceneVertex[] vertices =
        [
            new(new(-halfExtent, -halfExtent, 0), -Vector3.UnitZ, new(0, 1)),
            new(new(halfExtent, -halfExtent, 0), -Vector3.UnitZ, new(1, 1)),
            new(new(halfExtent, halfExtent, 0), -Vector3.UnitZ, new(1, 0)),
            new(new(-halfExtent, halfExtent, 0), -Vector3.UnitZ, new(0, 0)),
        ];
        byte[] white = [255, 255, 255, 255];
        var snapshot = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2],
            [new("mat0", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1, 0)],
            [new("white", 1, 1, white)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 30),
            lightDirection: -Vector3.UnitZ);
        return new(
            new(snapshot, [new(Vector3.One, DoubleSided: true)], new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false));
    }

    private static OriginalFrameScene QuadWithOutlineFrame(bool characterOutline)
    {
        float h = 0.6f;
        SceneVertex[] vertices =
        [
            new(new(-h, -h, 0), -Vector3.UnitZ, new(0, 1)),
            new(new( h, -h, 0), -Vector3.UnitZ, new(1, 1)),
            new(new( h,  h, 0), -Vector3.UnitZ, new(1, 0)),
            new(new(-h,  h, 0), -Vector3.UnitZ, new(0, 0)),
        ];
        byte[] white = [255, 255, 255, 255];
        var s = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2, 0, 1, 2, 0, 2, 3],
            [new("mat0", 0, 12, Vector4.One, Vector3.Zero, Vector3.Zero, 1, 0)],
            [new("white", 1, 1, white)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 30),
            lightDirection: -Vector3.UnitZ);
        var surface = new OriginalStyleScene(s, [new(Vector3.One, DoubleSided: false)],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));
        var outlineVerts = s.Vertices.ToArray().Select(v => new OriginalOutlineVertex(
            v.Position,
            Vector3.Normalize(new Vector3(v.Position.X, v.Position.Y, 0)),
            OriginalOutlineVertexMode.Expand,
            1f,
            0)).ToArray();
        var outlineData = new OriginalOutlineData(outlineVerts, [new(0.25f, new Vector4(0, 0, 0, 1), true)]);
        var outlineOpts = new OriginalOutlineOptions(new(0, 0, 0, 1), Matrix4x4.Identity, s.Camera.Eye, 30f, 5f, true);
        var matFlags = characterOutline
            ? new OriginalFrameMaterialFlags(true, true, true) { CharacterOutlineStyle = new CharacterOutlineStyle(0.15f, Vector4.UnitW, true) }
            : new OriginalFrameMaterialFlags(true, true, true) { OutlineWidthScale = 2f };
        return new(surface, outlineData, outlineOpts, new(OriginalAlphaBlendMode.Normal, true, false), [matFlags]);
    }

    private static OriginalFrameScene FrontSurfaceAndBackOutlineFrame(bool characterOutline)
    {
        float h = 0.6f;
        SceneVertex[] vertices =
        [
            new(new(-h, -h, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new( h, -h, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new( h,  h, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new(-h,  h, 0f), -Vector3.UnitZ, new(0, 0)),
            new(new(-h, -h, 0.35f), Vector3.Normalize(new(-h, -h, -0.25f)), new(0, 1)),
            new(new( h, -h, 0.35f), Vector3.Normalize(new( h, -h, -0.25f)), new(1, 1)),
            new(new( h,  h, 0.35f), Vector3.Normalize(new( h,  h, -0.25f)), new(1, 0)),
            new(new(-h,  h, 0.35f), Vector3.Normalize(new(-h,  h, -0.25f)), new(0, 0)),
        ];
        byte[] white = [255, 255, 255, 255];
        var s = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7],
            [new("mat0", 0, 12, Vector4.One, Vector3.Zero, Vector3.Zero, 1, 0)],
            [new("white", 1, 1, white)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 30),
            lightDirection: -Vector3.UnitZ);
        var surface = new OriginalStyleScene(s, [new(Vector3.One, DoubleSided: false)],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));
        var outlineVerts = s.Vertices.ToArray().Select(v => new OriginalOutlineVertex(
            v.Position,
            Vector3.Normalize(new Vector3(v.Position.X, v.Position.Y, 0)),
            OriginalOutlineVertexMode.Expand,
            1f,
            0)).ToArray();
        var outlineData = new OriginalOutlineData(outlineVerts, [new(0.25f, new Vector4(0, 0, 0, 1), true)]);
        var outlineOpts = new OriginalOutlineOptions(new(0, 0, 0, 1), Matrix4x4.Identity, s.Camera.Eye, 30f, 5f, true);
        var matFlags = characterOutline
            ? new OriginalFrameMaterialFlags(true, true, true) { CharacterOutlineStyle = new CharacterOutlineStyle(0.15f, Vector4.UnitW, true) }
            : new OriginalFrameMaterialFlags(true, true, true) { OutlineWidthScale = 2f };
        return new(surface, outlineData, outlineOpts, new(OriginalAlphaBlendMode.Normal, true, false), [matFlags]);
    }
}
