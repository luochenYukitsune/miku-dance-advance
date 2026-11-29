using System.Text.Json;
using Mmd.Modern.App;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.PluginApi2.E2E.Tests.Harness;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput;
using Mmd.Modern.ViewOutput.D3D12;
using Xunit;

namespace Mmd.Modern.PluginApi2.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F05")]
public sealed class T2_F05_StyleHooksNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F05_01_BrokenHlslInVsOrOutlineHookFailsCompileCleanlyWithoutCrashingHost()
    {
        using var scope = new E2ETempScope();
        string cacheDir = scope.Subdir("dxc-cache");
        string fxcDir = Path.Combine(cacheDir, "Fxc");
        string uniqueTag = Guid.NewGuid().ToString("N");

        var brokenModule = new StyleShaderModule(
            "e2e-broken-vs-" + uniqueTag,
            """
            THIS IS INVALID HLSL EVERYWHERE ;;;
            #ifdef MDA_STYLE_TARGET_VS
            void MdaStyleVertexDeform(inout Input v) { THIS IS INVALID HLSL ;;; }
            #endif
            """,
            StyleShaderHookMask.HasStyleShaderCode | StyleShaderHookMask.VertexDeform);

        var d3dBroken = D3D12StylePluginAdapter.ToD3D12ShaderModule(brokenModule);
        d3dBroken.Validate();

        string? previousEnv = Environment.GetEnvironmentVariable("MMD_DXC_CACHE");
        Environment.SetEnvironmentVariable("MMD_DXC_CACHE", cacheDir);
        try
        {
            await D3D12ShaderPrewarmer.PrewarmAsync(
                new D3D12ShaderWarmupSpec { Outline = false, CharacterOutline = false },
                maxParallelism: 1,
                cancellationToken: Token);
            int baselineCount = Directory.Exists(fxcDir)
                ? Directory.GetFiles(fxcDir, "*.bin", SearchOption.AllDirectories).Length
                : 0;

            await D3D12ShaderPrewarmer.PrewarmAsync(
                new D3D12ShaderWarmupSpec
                {
                    Outline = false,
                    CharacterOutline = false,
                    StylizedVariants = [new D3D12ShaderStyleWarmupVariant("e2e.broken." + uniqueTag, d3dBroken)]
                },
                maxParallelism: 1,
                cancellationToken: Token);

            int afterBrokenCount = Directory.Exists(fxcDir)
                ? Directory.GetFiles(fxcDir, "*.bin", SearchOption.AllDirectories).Length
                : 0;
            Assert.Equal(baselineCount, afterBrokenCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MMD_DXC_CACHE", previousEnv);
        }
    }

    [Fact]
    public void T2_F05_02_OutOfBoundsStyleDrawDataResourceBindingsAreRejectedBeforeGpuRecord()
    {
        var oversizeCb = new StyleDrawData("mod", ConstantBufferData: new byte[StyleResourceLimits.MaxConstantBufferBytes + 1]);
        Assert.ThrowsAny<Exception>(() => D3D12StylePluginAdapter.ToD3D12DrawData(oversizeCb));

        var badTexSlot = new StyleDrawData("mod", TextureBindings: [new StyleTextureBinding(StyleResourceLimits.MaxTextureSlots, 0)]);
        Assert.ThrowsAny<Exception>(() => D3D12StylePluginAdapter.ToD3D12DrawData(badTexSlot));

        var badBufSlot = new StyleDrawData("mod", BufferBindings: [new StyleBufferBinding(StyleResourceLimits.MaxStructuredBufferSlots, StyleBufferKind.CustomStructured)]);
        Assert.ThrowsAny<Exception>(() => D3D12StylePluginAdapter.ToD3D12DrawData(badBufSlot));
    }

    [Fact]
    public void T2_F05_04_StyleModuleClaimingHooksWithEmptyHlslIsRejectedCleanly()
    {
        var emptyModule = new StyleShaderModule(
            "e2e-empty-hlsl",
            string.Empty,
            StyleShaderHookMask.HasStyleShaderCode | StyleShaderHookMask.VertexDeform);

        Assert.Throws<ArgumentException>(() => D3D12StylePluginAdapter.ToD3D12ShaderModule(emptyModule));
        Assert.Throws<ArgumentException>(() => new D3D12PluginShaderModule(
            "e2e-empty-hlsl",
            string.Empty,
            D3D12StyleShaderHookMask.HasStyleShaderCode | D3D12StyleShaderHookMask.VertexDeform).Validate());
    }

    [Fact]
    public void T2_F05_05_MalformedStyleGlobalParametersJsonInPmaIsRejectedCleanlyOnLoad()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);

        string pmaPath = scope.FilePath("bad-globals.pma");
        using var badExt = JsonDocument.Parse("""
            {
              "styles": {
                "e2e.style": {
                  "saturationScale": -99999,
                  "unknownGarbageField": "ignored-or-rejected"
                }
              }
            }
            """);

        PmaProjectStore.Save(
            pmaPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-cache"),
                OptionalExtensions = new Dictionary<string, JsonElement>
                {
                    [PmaProjectStore.StyleGlobalParametersExtensionName] = badExt.RootElement.Clone()
                }
            },
            Token);

        Assert.Throws<InvalidDataException>(() =>
            PmaPluginExtensionCodecs.DecodeStyleGlobalParameters(badExt.RootElement));

        using var ws = new EditorProjectWorkspace
        {
            PackageCacheDirectory = scope.Subdir("open-cache"),
            PhysicsProviderFactory = static () => new NoPhysicsProvider()
        };
        Assert.Throws<InvalidDataException>(() => ws.Open(pmaPath, Token));
        Assert.Null(ws.Session);
    }
}

[Trait("Tier", "Tier2")]
[Trait("Feature", "F05")]
[Collection(E2EGpuCollection.Name)]
public sealed class T2_F05_StyleHooksGpuNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class NanVertexStyle : RenderingStyleDefinitionBase
    {
        public override string StyleId => "e2e.nan-vs";
        public override LocalizedText DisplayName => LocalizedText.From("NaN VS");
        public override IReadOnlyList<StyleShaderModule> GetShaderModules() =>
        [
            new StyleShaderModule(
                "nan-vs",
                """
                #ifdef MDA_STYLE_TARGET_VS
                void MdaStyleVertexDeform(inout Input v)
                {
                    if (v.Position.x > 0.0)
                        v.Position = float3(asfloat(0x7fc00000), v.Position.y, v.Position.z);
                }
                #endif
                #ifdef MDA_STYLE_TARGET_PS
                float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color)
                {
                    return color;
                }
                #endif
                """,
                StyleShaderHookMask.HasStyleShaderCode
                    | StyleShaderHookMask.VertexDeform
                    | StyleShaderHookMask.FinalEntryPost)
        ];

        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
            => new("nan-vs");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_F05_03_NanVertexOffsetInStyleHookDoesNotCauseD3D12DeviceRemoval()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene, styleId: "e2e.nan-vs");

        var catalog = new D3D12ViewStyleCatalog([new NanVertexStyle()]);
        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(width, height, styleCatalog: catalog);
        using var lease = await renderer.CaptureAsync(frame, Token);
        Assert.Equal(width * height * 4, lease.Pixels.Length);

        // Subsequent capture verifies device remains healthy without DXGI_ERROR_DEVICE_REMOVED.
        using var followUp = await renderer.CaptureAsync(frame, Token);
        Assert.Equal(width * height * 4, followUp.Pixels.Length);
    }
}
