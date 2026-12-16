// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F05")]
public sealed class T2_F05_StyleHooksNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F05_01_BrokenHlslInV2SurfaceHookFailsCompileCleanlyWithoutCrashingHost()
    {
        using var scope = new E2ETempScope();
        string cacheDir = scope.Subdir("dxc-cache");
        string uniqueTag = Guid.NewGuid().ToString("N");

        var brokenSpec = new ModernV2PluginSurfaceShaderSpec(
            "e2e-broken-v2-" + uniqueTag,
            """
            THIS IS INVALID HLSL EVERYWHERE ;;;
            MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) { THIS IS INVALID HLSL ;;; }
            """);

        string? previousEnv = Environment.GetEnvironmentVariable("MMD_DXC_CACHE");
        Environment.SetEnvironmentVariable("MMD_DXC_CACHE", cacheDir);
        try
        {
            await D3D12ShaderPrewarmer.PrewarmAsync(
                new D3D12ShaderWarmupSpec { PipelineMode = RenderPipelineMode.ModernV2, IncludeModernV2Core = false },
                maxParallelism: 1,
                cancellationToken: Token);
            int baselineCount = Directory.Exists(cacheDir)
                ? Directory.GetFiles(cacheDir, "cache.bin", SearchOption.AllDirectories).Length
                : 0;

            await D3D12ShaderPrewarmer.PrewarmAsync(
                new D3D12ShaderWarmupSpec
                {
                    PipelineMode = RenderPipelineMode.ModernV2,
                    IncludeModernV2Core = false,
                    ModernV2PluginVariants = [brokenSpec]
                },
                maxParallelism: 1,
                cancellationToken: Token);

            int afterBrokenCount = Directory.Exists(cacheDir)
                ? Directory.GetFiles(cacheDir, "cache.bin", SearchOption.AllDirectories).Length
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

    private sealed class NanVertexStyle : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => "e2e.nan-vs";
        public override LocalizedText DisplayName => LocalizedText.From("NaN VS");
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
        public override IReadOnlyList<StyleShaderModule> GetShaderModules() =>
            [new StyleShaderModule("default", null, StyleShaderHookMask.None)];

        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
            => new("default");

        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [
            new StyleV2ShaderModule(
                "nan-v2",
                """
                MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                {
                    MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                    if (input.WorldPosition.x > 0.0)
                        o.ColorLinear = float3(asfloat(0x7fc00000), o.ColorLinear.y, o.ColorLinear.z);
                    return o;
                }
                """,
                StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                StyleV2SurfaceFeatures.CustomSurfaceEval)
        ];

        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
            => new("nan-v2", new StyleV2MaterialSurfaceContract(semanticRole));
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
