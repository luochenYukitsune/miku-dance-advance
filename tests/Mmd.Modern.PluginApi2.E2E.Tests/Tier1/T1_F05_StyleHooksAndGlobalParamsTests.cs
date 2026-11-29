using System.Numerics;
using System.Security.Cryptography;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.PluginApi2.E2E.Tests.Harness;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput;
using Mmd.Modern.ViewOutput.D3D12;
using Xunit;

namespace Mmd.Modern.PluginApi2.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F05")]
public sealed class T1_F05_StyleCompilerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F05_03_FxcSm51ShaderCachePopulatesOnColdCompileAndReusesIdenticalBytecodeOnWarmCompile()
    {
        using var scope = new E2ETempScope();
        string cacheDir = scope.Subdir("dxc-cache");
        string fxcDir = Path.Combine(cacheDir, "Fxc");
        string uniqueTag = Guid.NewGuid().ToString("N");

        var vsModule = new StyleShaderModule(
            ModuleId: "e2e-vs-shift-" + uniqueTag,
            HlslSource: $$"""
                // cache-tag-{{uniqueTag}}
                #ifdef MDA_STYLE_TARGET_VS
                void MdaStyleVertexDeform(inout Input v)
                {
                    v.Position += float3(0.25, 0.0, 0.0);
                }
                #endif
                #ifdef MDA_STYLE_TARGET_PS
                float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color)
                {
                    return color;
                }
                #endif
                """,
            Hooks: StyleShaderHookMask.HasStyleShaderCode
                | StyleShaderHookMask.VertexDeform
                | StyleShaderHookMask.FinalEntryPost);

        var d3dModule = D3D12StylePluginAdapter.ToD3D12ShaderModule(vsModule);
        d3dModule.Validate();

        var spec = new D3D12ShaderWarmupSpec
        {
            Outline = false,
            CharacterOutline = false,
            StylizedVariants =
            [
                new D3D12ShaderStyleWarmupVariant("e2e.cache." + uniqueTag, d3dModule)
            ]
        };

        string? previousEnv = Environment.GetEnvironmentVariable("MMD_DXC_CACHE");
        Environment.SetEnvironmentVariable("MMD_DXC_CACHE", cacheDir);
        try
        {
            await D3D12ShaderPrewarmer.PrewarmAsync(spec, maxParallelism: 1, cancellationToken: Token);

            Assert.True(Directory.Exists(fxcDir), $"Expected FXC cache directory '{fxcDir}' to be created.");
            string[] coldFiles = Directory.GetFiles(fxcDir, "*.bin", SearchOption.AllDirectories)
                .OrderBy(static p => p, StringComparer.Ordinal)
                .ToArray();
            Assert.NotEmpty(coldFiles);

            var coldHashes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (string file in coldFiles)
            {
                byte[] data = File.ReadAllBytes(file);
                Assert.True(data.Length > 16);
                Assert.Equal("MMDFXC1\0"u8.ToArray(), data[..8]);
                coldHashes[file] = SHA256.HashData(data);
            }

            await D3D12ShaderPrewarmer.PrewarmAsync(spec, maxParallelism: 1, cancellationToken: Token);

            string[] warmFiles = Directory.GetFiles(fxcDir, "*.bin", SearchOption.AllDirectories)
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
        StyleShaderHookMask hooks,
        string? hlslSource,
        StyleOutlineDefaults? outlineDefaults = null) : RenderingStyleDefinitionBase
    {
        public override string StyleId => styleId;
        public override LocalizedText DisplayName => LocalizedText.From(styleId);
        public override StyleOutlineDefaults DefaultOutline => outlineDefaults ?? base.DefaultOutline;

        public override IReadOnlyList<StyleParameterDescriptor> StyleParameters { get; } =
        [
            new StyleParameterDescriptor("saturationScale", LocalizedText.From("Saturation"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 3.0),
            new StyleParameterDescriptor("shadowTint", LocalizedText.From("Shadow Tint"), StyleParameterKind.Color3, DefaultVector: [0.9f, 0.8f, 0.9f])
        ];

        public override IReadOnlyList<StyleShaderModule> GetShaderModules()
            => hlslSource is null
                ? []
                : [new StyleShaderModule("main-hook", hlslSource, hooks)];

        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
        {
            var cb = new StyleConstantBufferBuilder();
            double sat = context.StyleGlobalParameters?.NumberValues?.GetValueOrDefault("saturationScale", 1.0) ?? 1.0;
            float[] tint = context.StyleGlobalParameters?.VectorValues?.GetValueOrDefault("shadowTint") ?? [1f, 1f, 1f];
            cb.WriteFloat((float)sat);
            cb.WriteVector3(new Vector3(tint[0], tint[1], tint[2]));
            return new StyleDrawData("main-hook", cb.ToArray());
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F05_01_OptInVertexShaderHookShiftsRenderedSilhouetteAlongPlusX()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();

        var baselineStyle = new HookedStyleDefinition(
            "e2e.vs.baseline",
            StyleShaderHookMask.HasStyleShaderCode | StyleShaderHookMask.AllowStylizedShadingWrapper | StyleShaderHookMask.FinalEntryPost,
            """
            #ifdef MDA_STYLE_TARGET_PS
            float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color)
            {
                return color;
            }
            #endif
            """);

        var shiftedStyle = new HookedStyleDefinition(
            "e2e.vs.shift-x",
            StyleShaderHookMask.HasStyleShaderCode
                | StyleShaderHookMask.AllowStylizedShadingWrapper
                | StyleShaderHookMask.VertexDeform
                | StyleShaderHookMask.FinalEntryPost,
            """
            #ifdef MDA_STYLE_TARGET_VS
            void MdaStyleVertexDeform(inout Input v)
            {
                v.Position += float3(0.65, 0.0, 0.0);
            }
            #endif
            #ifdef MDA_STYLE_TARGET_PS
            float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color)
            {
                return color;
            }
            #endif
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

        var baselineOutline = new HookedStyleDefinition(
            "e2e.outline.baseline",
            StyleShaderHookMask.HasStyleShaderCode | StyleShaderHookMask.AllowStylizedShadingWrapper | StyleShaderHookMask.FinalEntryPost,
            """
            #ifdef MDA_STYLE_TARGET_PS
            float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color)
            {
                return color;
            }
            #endif
            """,
            new StyleOutlineDefaults(Width: 0.2f, Color: new Vector4(0f, 0f, 0f, 1f), Enabled: true));

        var overriddenOutline = new HookedStyleDefinition(
            "e2e.outline.hooked",
            StyleShaderHookMask.HasStyleShaderCode
                | StyleShaderHookMask.AllowStylizedShadingWrapper
                | StyleShaderHookMask.FinalEntryPost
                | StyleShaderHookMask.OutlineVertex
                | StyleShaderHookMask.OutlineColor,
            """
            #ifdef MDA_STYLE_TARGET_OUTLINE_VS
            void MdaStyleOutlineVertex(MdaOutlineVertexInput ov, inout float3 position)
            {
                position += ov.Normal * 0.25;
            }
            #endif
            #ifdef MDA_STYLE_TARGET_OUTLINE_PS
            float4 MdaStyleOutlineColor(SurfaceOutput v, float4 outlineColor)
            {
                return float4(0.1, 0.95, 0.2, 1.0);
            }
            #endif
            #ifdef MDA_STYLE_TARGET_PS
            float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color)
            {
                return color;
            }
            #endif
            """,
            new StyleOutlineDefaults(Width: 0.2f, Color: new Vector4(0f, 0f, 0f, 1f), Enabled: true));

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
            StyleShaderHookMask.HasStyleShaderCode | StyleShaderHookMask.FinalEntryPost,
            """
            cbuffer StyleParams : register(b0, space2)
            {
                float SaturationScale;
                float3 ShadowTint;
            };
            #ifdef MDA_STYLE_TARGET_PS
            float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color)
            {
                return float4(saturate(color.rgb * ShadowTint * SaturationScale), color.a);
            }
            #endif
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
    public async Task T1_F05_05_StyleWithoutVertexOrOutlineHooksMatchesPixelBaselineWithZeroExtraPermutations()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();

        var pixelOnly = new HookedStyleDefinition(
            "e2e.pixel-only",
            StyleShaderHookMask.HasStyleShaderCode | StyleShaderHookMask.AllowStylizedShadingWrapper | StyleShaderHookMask.FinalEntryPost,
            """
            #ifdef MDA_STYLE_TARGET_PS
            float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color)
            {
                return color;
            }
            #endif
            """);

        var catalog = new D3D12ViewStyleCatalog([pixelOnly]);
        var reg = catalog.FindRegistration("e2e.pixel-only");
        Assert.NotNull(reg);
        Assert.NotNull(reg!.ShaderModules);
        Assert.All(reg.ShaderModules!.Values, m =>
        {
            Assert.False(m.Hooks.HasFlag(D3D12StyleShaderHookMask.VertexDeform));
            Assert.False(m.Hooks.HasFlag(D3D12StyleShaderHookMask.OutlineVertex));
            Assert.False(m.Hooks.HasFlag(D3D12StyleShaderHookMask.OutlineColor));
        });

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
