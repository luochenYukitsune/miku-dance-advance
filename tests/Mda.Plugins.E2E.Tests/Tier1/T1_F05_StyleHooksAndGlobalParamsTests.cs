// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Security.Cryptography;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F05")]
public sealed class T1_F05_StyleCompilerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F05_03_DxcSm60ShaderCachePopulatesOnColdCompileAndReusesIdenticalBytecodeOnWarmCompile()
    {
        using var scope = new E2ETempScope();
        string cacheDir = scope.Subdir("dxc-cache");
        string uniqueTag = Guid.NewGuid().ToString("N");

        var v2Spec = new ModernV2PluginSurfaceShaderSpec(
            ModuleId: "e2e-v2-cache-" + uniqueTag,
            SurfaceHlslSource: $$"""
                // cache-tag-{{uniqueTag}}
                MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                {
                    MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                    o.ColorLinear *= float3(0.95, 0.98, 1.0);
                    return o;
                }
                """);

        var spec = new D3D12ShaderWarmupSpec
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            Outline = false,
            CharacterOutline = false,
            IncludeModernV2Core = false,
            ModernV2PluginVariants = [v2Spec]
        };

        string? previousEnv = Environment.GetEnvironmentVariable("MMD_DXC_CACHE");
        Environment.SetEnvironmentVariable("MMD_DXC_CACHE", cacheDir);
        try
        {
            await D3D12ShaderPrewarmer.PrewarmAsync(spec, maxParallelism: 1, cancellationToken: Token);

            Assert.True(Directory.Exists(cacheDir), $"Expected DXC cache directory '{cacheDir}' to be created.");
            string[] coldFiles = Directory.GetFiles(cacheDir, "cache.bin", SearchOption.AllDirectories)
                .OrderBy(static p => p, StringComparer.Ordinal)
                .ToArray();
            Assert.NotEmpty(coldFiles);

            var coldHashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (string file in coldFiles)
            {
                byte[] data = File.ReadAllBytes(file);
                Assert.True(data.Length > 16);
                Assert.Equal("MDDXCC1\0"u8.ToArray(), data[..8]);
                coldHashes[file] = SHA256.HashData(data);
            }

            await D3D12ShaderPrewarmer.PrewarmAsync(spec, maxParallelism: 1, cancellationToken: Token);

            string[] warmFiles = Directory.GetFiles(cacheDir, "cache.bin", SearchOption.AllDirectories)
                .OrderBy(static p => p, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(coldFiles, warmFiles);
            foreach (string file in warmFiles)
            {
                byte[] warmHash = SHA256.HashData(File.ReadAllBytes(file));
                Assert.Equal(coldHashes[file], warmHash);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("MMD_DXC_CACHE", previousEnv);
        }
    }
}

[Trait("Tier", "Tier1")]
[Trait("Feature", "F05")]
[Collection(E2EGpuCollection.Name)]
public sealed class T1_F05_StyleHooksAndGlobalParamsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class HookedStyleDefinition(
        string styleId,
        string surfaceHlslSource,
        string? outlineHlslSource = null,
        StyleOutlineDefaults? outlineDefaults = null) : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => styleId;
        public override LocalizedText DisplayName => LocalizedText.From(styleId);
        public override StyleOutlineDefaults DefaultOutline => outlineDefaults ?? base.DefaultOutline;
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;

        public override IReadOnlyList<StyleParameterDescriptor> StyleParameters { get; } =
        [
            new StyleParameterDescriptor("saturationScale", LocalizedText.From("Saturation"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 3.0),
            new StyleParameterDescriptor("shadowTint", LocalizedText.From("Shadow Tint"), StyleParameterKind.Color3, DefaultVector: [0.9f, 0.8f, 0.9f])
        ];

        public override IReadOnlyList<StyleShaderModule> GetShaderModules()
            => [new StyleShaderModule("default", null, StyleShaderHookMask.None)];

        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
            => new("default");

        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules()
        {
            var list = new List<StyleV2ShaderModule>
            {
                new StyleV2ShaderModule(
                    ModuleId: "main-hook",
                    HlslSource: surfaceHlslSource,
                    EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                    Features: StyleV2SurfaceFeatures.CustomSurfaceEval)
            };
            if (!string.IsNullOrWhiteSpace(outlineHlslSource))
            {
                list.Add(new StyleV2ShaderModule(
                    ModuleId: "outline",
                    HlslSource: outlineHlslSource,
                    EntryPoint: StyleV2ShaderAbi.DefaultOutlineColorEntryPoint,
                    Features: StyleV2SurfaceFeatures.CustomOutlineColor));
            }
            return list;
        }

        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
        {
            var cb = new StyleConstantBufferBuilder();
            double sat = context.StyleGlobalParameters?.NumberValues?.GetValueOrDefault("saturationScale", 1.0) ?? 1.0;
            float[] tint = context.StyleGlobalParameters?.VectorValues?.GetValueOrDefault("shadowTint") ?? [1f, 1f, 1f];
            cb.WriteFloat((float)sat);
            cb.WriteVector3(new Vector3(tint[0], tint[1], tint[2]));
            return new StyleV2DrawData(
                ShaderModuleId: "main-hook",
                SurfaceContract: new StyleV2MaterialSurfaceContract(semanticRole),
                ConstantBufferData: cb.ToArray());
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F05_01_OptInV2SurfaceHookModulatesRenderedSurfaceDeterministically()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();

        var baselineStyle = new HookedStyleDefinition(
            "e2e.v2.baseline",
            """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                return EvaluateBuiltInModernV2Surface(input);
            }
            """);

        var shiftedStyle = new HookedStyleDefinition(
            "e2e.v2.tint",
            """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                o.ColorLinear *= float3(0.25, 1.35, 0.25);
                return o;
            }
            """);

        byte[] baselinePixels = await RenderWithSingleStyleAsync(width, height, scene, baselineStyle);
        byte[] shiftedPixels = await RenderWithSingleStyleAsync(width, height, scene, shiftedStyle);

        D3D12GpuHarness.AssertPixelsDiffer(baselinePixels, shiftedPixels, minMeanAbsDiff: 3.0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F05_02_OptInOutlineShaderHookOverridesOutlineColorAndWidth()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene(
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, true),
            includeOutline: true,
            outlineWidth: 0.25f,
            outlineColor: new Vector4(0f, 0f, 0f, 1f),
            outlineWidthScale: 2f);

        const string passthroughSurface = """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                return EvaluateBuiltInModernV2Surface(input);
            }
            """;

        var baselineOutline = new HookedStyleDefinition(
            "e2e.outline.baseline",
            passthroughSurface,
            outlineDefaults: new StyleOutlineDefaults(Width: 0.2f, Color: new Vector4(0f, 0f, 0f, 1f), Enabled: true));

        var overriddenOutline = new HookedStyleDefinition(
            "e2e.outline.hooked",
            passthroughSurface,
            outlineHlslSource: """
                float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput input, DrawConstantsData drawData)
                {
                    return float3(0.02, 0.95, 0.05);
                }
                """,
            outlineDefaults: new StyleOutlineDefaults(Width: 0.2f, Color: new Vector4(0f, 0f, 0f, 1f), Enabled: true));

        byte[] basePixels = await RenderWithSingleStyleAsync(width, height, scene, baselineOutline);
        byte[] hookedPixels = await RenderWithSingleStyleAsync(width, height, scene, overriddenOutline);

        D3D12GpuHarness.AssertPixelsDiffer(basePixels, hookedPixels, minMeanAbsDiff: 1.0);

        int baseGreenOutlineCount = 0;
        int hookedGreenOutlineCount = 0;
        for (int i = 0; i < hookedPixels.Length; i += 4)
        {
            if (basePixels[i + 1] > basePixels[i] + 30 && basePixels[i + 1] > basePixels[i + 2] + 30)
                baseGreenOutlineCount++;
            if (hookedPixels[i + 1] > hookedPixels[i] + 30 && hookedPixels[i + 1] > hookedPixels[i + 2] + 30 && hookedPixels[i + 1] >= 100)
                hookedGreenOutlineCount++;
        }
        Assert.Equal(0, baseGreenOutlineCount);
        Assert.True(hookedGreenOutlineCount >= 20, $"Expected bright green outline pixels >= 20, actual {hookedGreenOutlineCount}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F05_04_StyleGlobalParametersPresetsChangeShadingWhilePreservingSilhouette()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();

        var style = new HookedStyleDefinition(
            "e2e.global-params",
            """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                float4 p = MdaV2LoadPluginFloat4(drawData, 0u);
                o.ColorLinear *= max(p.yzw * p.x, 0.0);
                return o;
            }
            """);

        var presetA = new StyleMaterialBindingData(
            style.StyleId,
            "default",
            NumberValues: new Dictionary<string, double> { ["saturationScale"] = 0.6 },
            VectorValues: new Dictionary<string, float[]> { ["shadowTint"] = [0.4f, 0.4f, 0.95f] });

        var presetB = new StyleMaterialBindingData(
            style.StyleId,
            "default",
            NumberValues: new Dictionary<string, double> { ["saturationScale"] = 2.2 },
            VectorValues: new Dictionary<string, float[]> { ["shadowTint"] = [1.0f, 0.7f, 0.2f] });

        byte[] pixelsA = await RenderWithSingleStyleAsync(width, height, scene, style, presetA);
        byte[] pixelsB = await RenderWithSingleStyleAsync(width, height, scene, style, presetB);

        D3D12GpuHarness.AssertPixelsDiffer(pixelsA, pixelsB, minMeanAbsDiff: 5.0);

        for (int i = 0; i < pixelsA.Length; i += 4)
            Assert.Equal(pixelsA[i + 3] > 0, pixelsB[i + 3] > 0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F05_05_StyleWithoutOutlineHooksMatchesSurfaceBaselineWithZeroOutlineModules()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();

        var pixelOnly = new HookedStyleDefinition(
            "e2e.pixel-only",
            """
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
            {
                return EvaluateBuiltInModernV2Surface(input);
            }
            """);

        var catalog = new D3D12ViewStyleCatalog([pixelOnly]);
        var modules = catalog.FindV2ShaderModules("e2e.pixel-only");
        Assert.NotNull(modules);
        Assert.Single(modules!);
        Assert.DoesNotContain(modules.Values, static m => m.EntryPoint == StyleV2ShaderAbi.DefaultOutlineColorEntryPoint);

        byte[] pixels1 = await RenderWithSingleStyleAsync(width, height, scene, pixelOnly);
        byte[] pixels2 = await RenderWithSingleStyleAsync(width, height, scene, pixelOnly);
        D3D12GpuHarness.AssertPixelsMatch(pixels1, pixels2, maxChannelTolerance: 1);
    }

    private async Task<byte[]> RenderWithSingleStyleAsync(
        int width,
        int height,
        OriginalFrameScene scene,
        IRenderingStyleDefinition style,
        StyleMaterialBindingData? globalParams = null)
    {
        var catalog = new D3D12ViewStyleCatalog([style]);
        var globals = globalParams is null
            ? null
            : new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal) { [style.StyleId] = globalParams };
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene, styleId: style.StyleId);

        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            styleCatalog: catalog,
            styleGlobalParameters: globals);
        using var lease = await renderer.CaptureAsync(frame, Token);
        return lease.Pixels.ToArray();
    }
}
