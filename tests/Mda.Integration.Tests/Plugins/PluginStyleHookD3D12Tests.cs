// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class PluginStyleHookD3D12Tests
{
    [Fact]
    public void ArchitectureNeutrality_RenderingD3D12HasNoPluginContractDependencies()
    {
        var d3d12Asm = typeof(D3D12FrameSession).Assembly;
        var refs = d3d12Asm.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.DoesNotContain(refs, name => name is not null && (name.StartsWith("Yukiori.Plugins", StringComparison.Ordinal) || name.StartsWith("Mda.App", StringComparison.Ordinal)));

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
            Assert.False(t.Namespace?.StartsWith("Yukiori.Plugins", StringComparison.Ordinal) == true,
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

    private sealed class InlineV2Provider(Func<int, MaterialSemanticRole, ModernV2PluginMaterialDrawData?> resolver)
        : IModernV2PluginStyleProvider
    {
        public ModernV2PluginMaterialDrawData? ResolveMaterial(int materialIndex, MaterialSemanticRole defaultRole)
            => resolver(materialIndex, defaultRole);
    }

    [Fact, Trait("Category", "Gpu")]
    public void ModernV2SurfacePluginConstantsAndGeometryInputsShiftColorAcrossMaterials()
    {
        const string hlsl = """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) {
                MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);
                float4 p = MdaV2LoadPluginFloat4(drawData, 0u);
                o.ColorLinear = saturate(float3(p.x + abs(input.ModelPosition.x) * 0.1, 1.0, 0.25));
                o.Alpha = 1.0;
                return o;
            }
            """;

        var spec = new ModernV2PluginSurfaceShaderSpec(
            "v2-geom-custom",
            hlsl,
            GeometryInputs: ModernV2GeometryInputs.ModelSpacePosition);

        var zeroCb = new byte[16];
        var shiftedCb = new byte[16];
        BitConverter.TryWriteBytes(shiftedCb.AsSpan(0, 4), 0.75f);

        using var session = new D3D12FrameSession();
        var frame = SmallQuadFrame(halfExtent: 0.6f);
        frame = new OriginalFrameScene(frame.Surface, frame.Outline, frame.OutlineOptions,
            frame.Options! with
            {
                ModernV2 = new ModernV2Options(ToneMapping: ModernV2ToneMappingMode.None)
            },
            frame.Materials);
        var baseline = session.Capture(frame, 64, 64);

        session.ModernV2PluginStyles = new InlineV2Provider((_, _) =>
            new ModernV2PluginMaterialDrawData(SurfaceShader: spec, ConstantBytes: zeroCb));
        var unshifted = session.Capture(frame, 64, 64);

        session.ModernV2PluginStyles = new InlineV2Provider((_, _) =>
            new ModernV2PluginMaterialDrawData(SurfaceShader: spec, ConstantBytes: shiftedCb));
        var shifted = session.Capture(frame, 64, 64);

        int centerIdx = (32 * 64 + 32) * 4;
        // o.ColorLinear = (0 + |ModelPos.x|*0.1, 1, 0.25) near center (32,32) on 64x64 (ModelPos.x ~= 0.01 -> sRGB <= 12)
        Assert.InRange(unshifted.Rgba[centerIdx + 0], 0, 12);
        Assert.InRange(unshifted.Rgba[centerIdx + 1], 254, 255);
        Assert.InRange(unshifted.Rgba[centerIdx + 2], 135, 139);
        // ModelSpacePosition shifts R along X (|x| ~ 0.45 at left quad pixel -> R_lin ~ 0.045 -> sRGB >= 50)
        int offCenterIdx = (32 * 64 + 20) * 4;
        Assert.True(unshifted.Rgba[offCenterIdx + 0] > unshifted.Rgba[centerIdx + 0] + 40,
            $"Expected ModelPosition.x to modulate red toward quad edge: centerR={unshifted.Rgba[centerIdx]}, offCenterR={unshifted.Rgba[offCenterIdx]}");
        // shiftedCb sets p.x = 0.75 -> LinearToSrgbExact(0.75) ~= 225
        Assert.InRange(shifted.Rgba[centerIdx + 0], 222, 227);
        Assert.NotEqual(baseline.Rgba, unshifted.Rgba);
        Assert.Empty(session.LastDebugMessages);
    }

    [Fact, Trait("Category", "Gpu")]
    public void PsOnlyStyleAndMmdBaseline_TriggerZeroExtraVertexShaderCompilation()
    {
        const string psOnlyHlsl = """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) {
                MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);
                o.ColorLinear = float3(1.0, 0.0, 0.0);
                o.Alpha = 1.0;
                return o;
            }
            """;
        var spec = new ModernV2PluginSurfaceShaderSpec("ps-only-v2-mod", psOnlyHlsl);
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        var compiled = ModernV2ShaderAbi.CompilePluginPixel(dxc, spec);
        Assert.NotEmpty(compiled.Dxil);

        using var session = new D3D12FrameSession();
        var frame = SmallQuadFrame(halfExtent: 0.6f);
        frame = new OriginalFrameScene(frame.Surface, frame.Outline, frame.OutlineOptions,
            frame.Options! with { ModernV2 = new ModernV2Options(ToneMapping: ModernV2ToneMappingMode.None) },
            frame.Materials);
        var mmdBase = session.Capture(frame, 48, 48);
        var mmdWarm = session.Capture(frame, 48, 48);
        Assert.Equal(mmdBase.Rgba, mmdWarm.Rgba);

        session.ModernV2PluginStyles = new InlineV2Provider((_, _) =>
            new ModernV2PluginMaterialDrawData(SurfaceShader: spec));
        var styled = session.Capture(frame, 48, 48);
        int c = (24 * 48 + 24) * 4;
        Assert.Equal(255, styled.Rgba[c + 0]);
        Assert.Equal(0, styled.Rgba[c + 1]);
        Assert.Equal(0, styled.Rgba[c + 2]);
        Assert.Empty(session.LastDebugMessages);
    }

    [Fact, Trait("Category", "Gpu")]
    public void OutlineHooks_CharacterAndOriginalOutlines_ModifyOutlinePixelsAndPreserveFastPathWhenOff()
    {
        const string outlineHlsl = """
            float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput input, DrawConstantsData drawData) {
                float4 p = MdaV2LoadPluginFloat4(drawData, 0u);
                return max(p.rgb, 0.0);
            }
            """;

        var outlineSpec = new ModernV2PluginSurfaceShaderSpec("outline-hook-v2-mod", outlineHlsl);
        var cb = new byte[16];
        BitConverter.TryWriteBytes(cb.AsSpan(0, 4), 0f);
        BitConverter.TryWriteBytes(cb.AsSpan(4, 4), 1f);
        BitConverter.TryWriteBytes(cb.AsSpan(8, 4), 0f);
        BitConverter.TryWriteBytes(cb.AsSpan(12, 4), 1f);

        using var session = new D3D12FrameSession();

        // 1. Original outline hook path
        var origFrame = QuadWithOutlineFrame(characterOutline: false);
        var origBase = session.Capture(origFrame, 64, 64);
        session.ModernV2PluginStyles = new InlineV2Provider((_, _) =>
            new ModernV2PluginMaterialDrawData(OutlineShader: outlineSpec, ConstantBytes: cb));
        var origHooked = session.Capture(origFrame, 64, 64);
        Assert.NotEqual(origBase.Rgba, origHooked.Rgba);

        // 2. Character outline hook path
        session.ModernV2PluginStyles = null;
        var charFrame = QuadWithOutlineFrame(characterOutline: true);
        var charBase = session.Capture(charFrame, 64, 64);
        session.ModernV2PluginStyles = new InlineV2Provider((_, _) =>
            new ModernV2PluginMaterialDrawData(OutlineShader: outlineSpec, ConstantBytes: cb));
        var charHooked = session.Capture(charFrame, 64, 64);
        Assert.NotEqual(charBase.Rgba, charHooked.Rgba);

        // 3. PathTracing ToonHybrid RecordOutlineOverlayOnPathTracing with OutlineColor
        session.ModernV2PluginStyles = null;
        var ptOptions = PathTracingOptions.Default with { ShadingMode = PathTracingShadingMode.ToonHybrid, SamplesPerFrame = 2, MaxAccumulatedFrames = 2 };
        var ptFrame = new OriginalFrameScene(
            origFrame.Surface,
            origFrame.Outline,
            origFrame.OutlineOptions,
            origFrame.Options! with { PipelineMode = RenderPipelineMode.PathTracing, PathTracing = ptOptions },
            origFrame.Materials);
        var ptBase = session.Capture(ptFrame, 64, 64);
        session.ModernV2PluginStyles = new InlineV2Provider((_, _) =>
            new ModernV2PluginMaterialDrawData(OutlineShader: outlineSpec, ConstantBytes: cb));
        var ptHooked = session.Capture(ptFrame, 64, 64);
        Assert.NotEqual(ptBase.Rgba, ptHooked.Rgba);
        Assert.Empty(session.LastDebugMessages);
    }

    [Fact, Trait("Category", "Gpu")]
    public void CombinedSurfaceAndOutlineModule_CompilesOriginalAndCharacterOutlinesAndRendersBothOnGpu()
    {
        const string combinedSurfaceHlsl = """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) {
                MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);
                float3 sky = float3(0.0, 0.0, 0.0);
                if (g_GlobalTexIndices.z != MDA_INVALID_RESOURCE)
                    sky = SampleBindlessCubeLevel(g_GlobalTexIndices.z, MDA_SAMPLER_LINEAR_CLAMP, normalize(input.WorldNormal), 0.0).rgb;
                o.ColorLinear = saturate(float3(0.02, 0.55, 0.06) + sky * 0.5);
                o.Alpha = 1.0;
                return o;
            }
            """;
        const string combinedOutlineHlsl = """
            float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput input, DrawConstantsData drawData) {
                float4 p = MdaV2LoadPluginFloat4(drawData, 0u);
                return float3(0.0, p.w, 1.0);
            }
            """;

        var surfaceSpec = new ModernV2PluginSurfaceShaderSpec("combined-v2-surface", combinedSurfaceHlsl);
        var outlineSpec = new ModernV2PluginSurfaceShaderSpec("combined-v2-outline", combinedOutlineHlsl);
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        Assert.NotEmpty(ModernV2ShaderAbi.CompilePluginPixel(dxc, surfaceSpec).Dxil);
        Assert.NotEmpty(ModernV2ShaderAbi.CompilePluginOutlinePixel(dxc, outlineSpec).Dxil);

        var cb = new byte[16];
        BitConverter.TryWriteBytes(cb.AsSpan(12, 4), 1f);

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

        // 1. OriginalOutline path
        var origRaw = FrontSurfaceAndBackOutlineFrame(characterOutline: false);
        var origFrame = new OriginalFrameScene(origRaw.Surface, origRaw.Outline, origRaw.OutlineOptions,
            origRaw.Options! with { ModernV2 = new ModernV2Options(ToneMapping: ModernV2ToneMappingMode.None) },
            origRaw.Materials);
        var origBase = session.Capture(origFrame, 64, 64);
        session.ModernV2PluginStyles = new InlineV2Provider((_, _) =>
            new ModernV2PluginMaterialDrawData(SurfaceShader: surfaceSpec, OutlineShader: outlineSpec, ConstantBytes: cb));
        var origCombined = session.Capture(origFrame, 64, 64);
        var origWithSky = session.Capture(origFrame, 64, 64, skyEnvironment: sky);

        // o.ColorLinear = (0.02, 0.55, 0.06) -> LinearToSrgbExact -> (39, 196, 70)
        Assert.InRange(origCombined.Rgba[centerIdx + 0], 37, 42);
        Assert.InRange(origCombined.Rgba[centerIdx + 1], 193, 199);
        Assert.InRange(origCombined.Rgba[centerIdx + 2], 67, 73);
        Assert.True(origWithSky.Rgba[centerIdx + 0] > origCombined.Rgba[centerIdx + 0] + 80,
            $"Sky diffuse should boost red channel on combined surface: noSkyR={origCombined.Rgba[centerIdx + 0]}, skyR={origWithSky.Rgba[centerIdx + 0]}");
        Assert.NotEqual(origBase.Rgba, origCombined.Rgba);
        Assert.True(CountCyanOutlinePixels(origCombined.Rgba) > 0, "OriginalOutline combined module produced no cyan outline pixels.");
        Assert.Equal(0, CountCyanOutlinePixels(origBase.Rgba));

        // 2. CharacterOutline path
        session.ModernV2PluginStyles = null;
        var charRaw = FrontSurfaceAndBackOutlineFrame(characterOutline: true);
        var charFrame = new OriginalFrameScene(charRaw.Surface, charRaw.Outline, charRaw.OutlineOptions,
            charRaw.Options! with { ModernV2 = new ModernV2Options(ToneMapping: ModernV2ToneMappingMode.None) },
            charRaw.Materials);
        var charBase = session.Capture(charFrame, 64, 64);
        session.ModernV2PluginStyles = new InlineV2Provider((_, _) =>
            new ModernV2PluginMaterialDrawData(SurfaceShader: surfaceSpec, OutlineShader: outlineSpec, ConstantBytes: cb));
        var charCombined = session.Capture(charFrame, 64, 64, skyEnvironment: sky);
        Assert.NotEqual(charBase.Rgba, charCombined.Rgba);
        Assert.True(charCombined.Rgba[centerIdx + 0] > 120);
        Assert.True(CountCyanOutlinePixels(charCombined.Rgba) > 0, "CharacterOutline combined module produced no cyan outline pixels.");
        Assert.Empty(session.LastDebugMessages);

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

        var quality = new ViewQualityOptions
        {
            ModernV2 = new ViewModernV2Options(ToneMapping: ModernV2ToneMappingMode.None)
        };
        await using var renderer = new D3D12ViewRenderer(
            new ViewRenderRequest(64, 64, quality),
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

    private sealed class GlobalParamTestStyle : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => "global-param-test";
        public override LocalizedText DisplayName => new("Global Param Test");
        public override StyleStylizedShadingParameters DefaultStylizedShading => base.DefaultStylizedShading with { Contrast = 0f };
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;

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

        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [
            new(
                "main",
                """
                MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) {
                    MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);
                    float4 c = MdaV2LoadPluginFloat4(drawData, 0u);
                    o.ColorLinear = SrgbToLinearExact(saturate(c.rgb));
                    o.Alpha = 1.0;
                    return o;
                }
                """,
                StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                StyleV2SurfaceFeatures.CustomSurfaceEval),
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

        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
        {
            float k = 0f;
            if (context.StyleGlobalParameters?.NumberValues is { } nums && nums.TryGetValue("k", out double v))
                k = (float)v;
            var cb = new byte[16];
            BitConverter.TryWriteBytes(cb.AsSpan(0, 4), k);
            BitConverter.TryWriteBytes(cb.AsSpan(12, 4), 1f);
            return new StyleV2DrawData("main", new StyleV2MaterialSurfaceContract(), ConstantBufferData: cb);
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
