// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.Rendering.D3D12.ModernV2.RenderGraph;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>
/// Non-GPU CPU & DXC toolchain verification tests for Modern V2 (M1-M4):
/// - Embedded Modern V2 HLSL/HLSLI resources stay isolated from V1's 108-shader list.
/// - Upgraded DxcShaderCompiler compiles all Modern V2 SM6.0 VS/PS shaders through virtual IDxcIncludeHandler
///   with deterministic transitive dependency caching and ZERO string .Replace() / Regex patching.
/// - V2 Style Plugin ABI compiles modular plugins directly against BasePass.hlsl.
/// - Linear-space sRGB mipmap downsampling preserves physical mid-gray luminance (~188 vs sRGB 128).
/// - C#/HLSL interop struct layouts stay 16-byte aligned.
/// </summary>
public sealed class ModernV2EngineTests
{
    [Fact]
    public void V2EmbeddedShadersAreIsolatedFromV1EmbeddedShaderCount()
    {
        var v1Names = D3D12EmbeddedShaders.ListEmbeddedShaderNames();
        Assert.Equal(52, v1Names.Count);

        var v2Names = ModernV2ShaderLibrary.ListEmbeddedV2ShaderNames();
        Assert.Contains("ShaderInterop.hlsli", v2Names);
        Assert.Contains("Common.hlsli", v2Names);
        Assert.Contains("SurfaceContract.hlsli", v2Names);
        Assert.Contains("MaterialCommon.hlsli", v2Names);
        Assert.Contains("ShadowSampling.hlsli", v2Names);
        Assert.Contains("LightingFeedback.hlsli", v2Names);
        Assert.Contains("BasePass.hlsl", v2Names);
        Assert.Contains("OutlinePass.hlsl", v2Names);
        Assert.Contains("ShadowDepth.hlsl", v2Names);
        Assert.Contains("SkyBackground.hlsl", v2Names);
        Assert.Contains("PostSsaoGtao.hlsl", v2Names);
        Assert.Contains("PostContactShadow.hlsl", v2Names);
        Assert.Contains("PostDepthRim.hlsl", v2Names);
        Assert.Contains("PostBloom.hlsl", v2Names);
        Assert.Contains("PostToneMap.hlsl", v2Names);
        Assert.Contains("PostExtractReactive.hlsl", v2Names);
        Assert.Contains("PostResolveMsaa.hlsl", v2Names);
        Assert.Contains("NativeTaaHdr.hlsl", v2Names);
        Assert.Contains("RenderScaleFilter.hlsl", v2Names);
    }

    [Fact]
    public void DxcVirtualIncludeHandlerCompilesAllModernV2ShadersInSm60AndCachesDependencies()
    {
        var (compiler, tempRoot) = CreateIsolatedDxcCompiler();
        try
        {
            var includeSource = new EmbeddedV2IncludeSource();

            (string File, string Entry, string Profile, Dictionary<string, string?>? Defines)[] targets =
            [
                ("ShadowDepth.hlsl", "VSDepth", "vs_6_0", null),
                ("ShadowDepth.hlsl", "PSDepthCutout", "ps_6_0", null),
                ("SkyBackground.hlsl", "FullscreenVSMain", "vs_6_0", null),
                ("SkyBackground.hlsl", "PSSkyBackground", "ps_6_0", null),
                ("BasePass.hlsl", "VSMainV2", "vs_6_0", null),
                ("BasePass.hlsl", "PSMainV2", "ps_6_0", null),
                ("BasePass.hlsl", "VSMainV2", "vs_6_0", new() { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" }),
                ("BasePass.hlsl", "PSMainV2", "ps_6_0", new() { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" }),
                ("BasePass.hlsl", "PSEyeOverHair", "ps_6_0", new() { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" }),
                ("OutlinePass.hlsl", "VSOutline", "vs_6_0", null),
                ("OutlinePass.hlsl", "VSOutline", "vs_6_0", new() { ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" }),
                ("OutlinePass.hlsl", "PSOutline", "ps_6_0", null),
                ("PostSsaoGtao.hlsl", "PSSsaoRaw", "ps_6_0", null),
                ("PostSsaoGtao.hlsl", "PSSsaoBilateralComposite", "ps_6_0", null),
                ("PostContactShadow.hlsl", "PSContactShadow", "ps_6_0", null),
                ("PostContactShadow.hlsl", "PSContactShadow", "ps_6_0", new() { ["MDA_V2_CONTACT_MSAA"] = "1" }),
                ("PostDepthRim.hlsl", "PSDepthRim", "ps_6_0", null),
                ("PostBloom.hlsl", "PSBloomPrefilter", "ps_6_0", null),
                ("PostBloom.hlsl", "PSBloomDownsample", "ps_6_0", null),
                ("PostBloom.hlsl", "PSBloomUpsample", "ps_6_0", null),
                ("PostBloom.hlsl", "PSBloomComposite", "ps_6_0", null),
                ("PostBloom.hlsl", "PSDiffusionBlur", "ps_6_0", null),
                ("PostToneMap.hlsl", "PSToneMap", "ps_6_0", null),
                ("PostExtractReactive.hlsl", "PSExtractReactive", "ps_6_0", null),
                ("PostResolveMsaa.hlsl", "PSResolveMsaa", "ps_6_0", null),
                ("NativeTaaHdr.hlsl", "VSMain", "vs_6_0", null),
                ("NativeTaaHdr.hlsl", "PSTaaHdr", "ps_6_0", null),
                ("RenderScaleFilter.hlsl", "VSMain", "vs_6_0", null),
                ("RenderScaleFilter.hlsl", "PSMain", "ps_6_0", null),
            ];

            foreach (var t in targets)
            {
                string source = ModernV2ShaderLibrary.ReadEmbedded(t.File);
                DxcCompilationResult res = t.Profile.StartsWith("vs_", StringComparison.Ordinal)
                    ? compiler.CompileVertex(source, t.Entry, t.Profile, includeSource, t.Defines, $"ModernV2/{t.File}")
                    : t.Profile.StartsWith("cs_", StringComparison.Ordinal)
                        ? compiler.CompileCompute(source, t.Entry, t.Profile, includeSource, t.Defines, $"ModernV2/{t.File}")
                        : compiler.CompilePixel(source, t.Entry, t.Profile, includeSource, t.Defines, $"ModernV2/{t.File}");

                Assert.True(res.Dxil.Length > 32, $"Expected valid DXIL for {t.File}:{t.Entry}");
                Assert.Equal("DXBC"u8.ToArray(), res.Dxil[..4]);
                Assert.False(res.CacheHit);
            }

            int compilesAfterCold = compiler.CompileInvocationCount;
            Assert.Equal(targets.Length, compilesAfterCold);

            // Repeat compilation hits in-memory cache with ZERO extra DXC invocations
            string baseSrc = ModernV2ShaderLibrary.ReadEmbedded("BasePass.hlsl");
            var hit = compiler.CompilePixel(baseSrc, "PSMainV2", "ps_6_0", includeSource, null, "ModernV2/BasePass.hlsl");
            Assert.True(hit.CacheHit);
            Assert.Equal(compilesAfterCold, compiler.CompileInvocationCount);
        }
        finally
        {
            TryDeleteTemp(tempRoot);
        }
    }

    [Fact]
    public void DxcVirtualIncludeDependencyEditInvalidatesCacheKeyAndBlocksExternalFiles()
    {
        var (compiler, tempRoot) = CreateIsolatedDxcCompiler();
        try
        {
            const string mainSrc = """
                #include "VirtualHeader.hlsli"
                RWStructuredBuffer<uint> OutBuf : register(u0);
                [numthreads(1, 1, 1)]
                void CSMain(uint3 id : SV_DispatchThreadID) { OutBuf[id.x] = VIRTUAL_CONST; }
                """;

            var incV1 = new DxcDictionaryIncludeSource(new Dictionary<string, string>
            {
                ["VirtualHeader.hlsli"] = "#define VIRTUAL_CONST 11u\n",
            });
            var incV2 = new DxcDictionaryIncludeSource(new Dictionary<string, string>
            {
                ["VirtualHeader.hlsli"] = "#define VIRTUAL_CONST 22u\n",
            });

            var r1 = compiler.CompileCompute(mainSrc, "CSMain", "cs_6_0", incV1, null, "VirtualTest.hlsl");
            var r2 = compiler.CompileCompute(mainSrc, "CSMain", "cs_6_0", incV2, null, "VirtualTest.hlsl");
            Assert.NotEqual(r1.CacheKey, r2.CacheKey);
            Assert.NotEqual(r1.OutputHash, r2.OutputHash);

            // Unknown include outside the virtual map MUST fail cleanly without touching the OS filesystem.
            const string missingInclude = "#include \"DoesNotExistOnDiskOrVirtual.hlsli\"\n[numthreads(1,1,1)] void CSMain() {}\n";
            Assert.Throws<DxcShaderCompilationException>(() =>
                compiler.CompileCompute(missingInclude, "CSMain", "cs_6_0", incV1, null, "MissingTest.hlsl"));
        }
        finally
        {
            TryDeleteTemp(tempRoot);
        }
    }

    [Fact]
    public void V2PluginSurfaceAbiCompilesModularPluginWithoutStringSurgery()
    {
        var (compiler, tempRoot) = CreateIsolatedDxcCompiler();
        try
        {
            const string pluginHelper = """
                float3 PluginTintBoost(float3 c) { return c * float3(1.05, 0.98, 1.02); }
                """;
            const string pluginSurface = """
                #include "ModernV2/SurfaceContract.hlsli"
                #include "ModernV2/MaterialCommon.hlsli"
                #include "ModernV2/ShadowSampling.hlsli"
                #include "ModernV2/LightingFeedback.hlsli"
                #include "SamplePluginHelper.hlsli"

                MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                {
                    MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                    float4 param0 = MdaV2LoadPluginFloat4(drawData, 0u);
                    float4 auxTex = MdaV2SamplePluginTex2D(drawData, 0u, drawData.TexIndices1.z, input.Uv, float4(1, 1, 1, 1));
                    float3 ambient = MdaV2ComputeLowFrequencyAmbient(input.WorldNormal, input.ScreenUv, true);
                    o.ColorLinear = PluginTintBoost(o.ColorLinear * auxTex.rgb + ambient * 0.05 + param0.rgb * 0.01);
                    o.ReactiveMask = max(o.ReactiveMask, 0.25);
                    return o;
                }
                """;
            const string pluginOutline = """
                #include "ModernV2/SurfaceContract.hlsli"
                float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput input, DrawConstantsData drawData)
                {
                    float4 tint = MdaV2LoadPluginFloat4(drawData, 0u);
                    return max(drawData.OutlineColorAndWidth.rgb + tint.rgb * 0.1, 0.0);
                }
                """;

            var spec = new ModernV2PluginSurfaceShaderSpec(
                ModuleId: "test.v2.plugin",
                SurfaceHlslSource: pluginSurface,
                VirtualIncludes: new Dictionary<string, string> { ["SamplePluginHelper.hlsli"] = pluginHelper });

            var compiled = ModernV2ShaderAbi.CompilePluginPixel(compiler, spec, hasVertexExtras: true);
            Assert.True(compiled.Dxil.Length > 32);
            Assert.Equal("DXBC"u8.ToArray(), compiled.Dxil[..4]);

            var outlineSpec = new ModernV2PluginSurfaceShaderSpec("test.v2.outline", pluginOutline);
            var compiledOutline = ModernV2ShaderAbi.CompilePluginOutlinePixel(compiler, outlineSpec);
            Assert.True(compiledOutline.Dxil.Length > 32);
            Assert.Equal("DXBC"u8.ToArray(), compiledOutline.Dxil[..4]);
        }
        finally
        {
            TryDeleteTemp(tempRoot);
        }
    }

    [Fact]
    public void LinearSpaceSrgbMipmapDownsamplingPreservesPhysicalBrightnessAndCutoutAlpha()
    {
        // 4x4 checkerboard of pure black (0) and pure white (255), alpha = 255.
        var checker = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                byte v = (byte)((x + y) % 2 == 0 ? 255 : 0);
                int p = (y * 4 + x) * 4;
                checker[p] = v; checker[p + 1] = v; checker[p + 2] = v; checker[p + 3] = 255;
            }
        }

        // Legacy non-sRGB average produces 128 (21.6% physical light).
        var legacyChain = D3D12TextureMipmaps.BuildMipChain(4, 4, checker, srgb: false);
        Assert.Equal(128, legacyChain[1].Pixels[0]);

        // Linear-space sRGB average of 0.0 and 1.0 = 0.5 linear -> sRGB ~188!
        var srgbChain = D3D12TextureMipmaps.BuildMipChain(4, 4, checker, srgb: true);
        Assert.InRange(srgbChain[1].Pixels[0], 186, 189);
        Assert.Equal(255, srgbChain[1].Pixels[3]);
        Assert.InRange(srgbChain[2].Pixels[0], 186, 189);

        // Alpha-weighted cutout fringe in linear sRGB must NOT darken RGB into black halo.
        byte[] cutout =
        [
            240, 180, 120, 255,
            0, 0, 0, 0,
            0, 0, 0, 0,
            0, 0, 0, 0,
        ];
        var cutoutMips = D3D12TextureMipmaps.BuildMipChain(2, 2, cutout, srgb: true);
        Assert.Equal(240, cutoutMips[1].Pixels[0]);
        Assert.Equal(180, cutoutMips[1].Pixels[1]);
        Assert.Equal(120, cutoutMips[1].Pixels[2]);
        Assert.Equal(64, cutoutMips[1].Pixels[3]);
    }

    [Fact]
    public void ShaderInteropStructsAre16ByteAligned()
    {
        Assert.Equal(64, Marshal.SizeOf<ModernV2RootConstants>());
        Assert.Equal(0, Marshal.SizeOf<ModernV2FrameConstants>() % 16);
        Assert.Equal(0, Marshal.SizeOf<ModernV2DrawConstants>() % 16);
        Assert.Equal(80, Marshal.SizeOf<ModernV2NativeLightGpu>());
        Assert.Equal(0, Marshal.SizeOf<ModernV2PostConstants>() % 16);
        Assert.Equal(32, Marshal.SizeOf<ModernV2VertexExtra>());
    }

    [Fact]
    public void BloomThresholdMappingStaysStrictlyAboveDiffuseWhiteForDefaultSrgbThresholds()
    {
        float defThresh = Yukiori.Rendering.D3D12.ModernV2.Passes.ModernV2PostPasses.MapBloomThresholdToLinear(0.80f);
        float defKnee = Yukiori.Rendering.D3D12.ModernV2.Passes.ModernV2PostPasses.MapBloomSoftKneeToLinear(0.50f, defThresh);
        Assert.True(defThresh >= 1.20f, $"Default bloom linear threshold must exceed diffuse white (1.0), got {defThresh:F3}.");
        Assert.True(defThresh - defKnee > 1.02f, $"Threshold - knee ({defThresh - defKnee:F3}) must stay > 1.02 linear so diffuse white never blooms.");

        float prev = -1f;
        foreach (float t in new[] { 0.0f, 0.1f, 0.25f, 0.5f, 0.8f, 1.0f, 1.5f, 2.5f })
        {
            float mapped = Yukiori.Rendering.D3D12.ModernV2.Passes.ModernV2PostPasses.MapBloomThresholdToLinear(t);
            Assert.True(mapped >= prev, $"Expected monotonic bloom threshold mapping at {t}: {mapped} < {prev}");
            prev = mapped;
        }
    }

    [Fact]
    public void ToonUvTransformResolutionMatchesVerticalAuthoredAndHorizontalCommonPresets()
    {
        var horizTex = new SceneTexture("common-toon", 256, 1, new byte[256 * 4]);
        var vertTex = new SceneTexture("authored-toon", 4, 16, new byte[4 * 16 * 4]);

        var matCommon = new SceneMaterial("Face", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f)
        {
            ToonRamp = new SceneToonRampMetadata(SceneToonSourceKind.CommonPreset, CommonToonIndex: 0, Texture: horizTex),
        };
        Assert.Equal(new Vector4(1f, 0f, 0f, 0.5f), ModernV2SceneAnalyzer.ResolveToonUvTransform(matCommon, horizTex));

        var matVertDefault = new SceneMaterial("Body", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f);
        Assert.Equal(new Vector4(0f, -1f, 0.5f, 1f), ModernV2SceneAnalyzer.ResolveToonUvTransform(matVertDefault, vertTex));

        var explicitUv = new Vector4(0f, -1f, 0f, 1f);
        var matVertExplicit = new SceneMaterial("Hair", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f,
            ToonUvTransform: explicitUv);
        Assert.Equal(explicitUv, ModernV2SceneAnalyzer.ResolveToonUvTransform(matVertExplicit, vertTex));
    }

    [Fact]
    public void FaceBasisKeepsTheHeadUpAxisDuringPitch()
    {
        SceneVertex[] vertices =
        [
            new(new(-1, -1, 0), -Vector3.UnitZ, new(0, 1)),
            new(new(1, -1, 0), -Vector3.UnitZ, new(1, 1)),
            new(new(0, 1, 0), -Vector3.UnitZ, new(0, 0)),
        ];
        var face = new SceneMaterial("Face", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f);
        foreach (float y in new[] { -0.97999f, -0.98001f, -1f, 1f })
        {
            var rotation = Matrix4x4.CreateRotationX(MathF.Asin(y));
            var mesh = new SceneSnapshot(vertices, [0, 2, 1], [face], world: rotation);
            foreach (int[] faceIndices in new[] { new[] { 0 }, Array.Empty<int>() })
            {
                var basis = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(mesh, faceIndices);
                Vector3 up = Vector3.Cross(basis.Forward, basis.Right);
                Assert.True(Vector3.Dot(up, Vector3.TransformNormal(Vector3.UnitY, rotation)) > 0.999f);
            }
        }
    }

    [Fact]
    public void FaceBasisFollowsRotatedFaceMeshNormalsAndPlacesSphereCenterBehindFace()
    {
        var cam = new SceneCamera(new(0, 14f, -8f), new(0, 14f, 0), Vector3.UnitY, 6f, 0.1f, 50f, VerticalFovDegrees: 35f, LeftHanded: true);

        // 1. Face quad modeled facing +X (rotated 90 deg from default -Z) centered at (2, 14, 0)
        var vertsX = new SceneVertex[]
        {
            new(new(2f, 13f, -1f), Vector3.UnitX, new(0, 1)),
            new(new(2f, 13f,  1f), Vector3.UnitX, new(1, 1)),
            new(new(2f, 15f,  1f), Vector3.UnitX, new(1, 0)),
            new(new(2f, 15f, -1f), Vector3.UnitX, new(0, 0)),
        };
        uint[] idx = [0, 2, 1, 0, 3, 2];
        var faceMat = new[] { new SceneMaterial("Face", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f) };
        var snapX = new SceneSnapshot(vertsX, idx, faceMat, [], Matrix4x4.Identity, cam, Vector3.UnitY);

        var basisX = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(snapX, [0]);
        Assert.True(Vector3.Dot(basisX.Forward, Vector3.UnitX) > 0.99f, $"Expected +X face forward, got {basisX.Forward}");
        Assert.True(MathF.Abs(Vector3.Dot(basisX.Forward, basisX.Right)) < 1e-4f, $"Expected orthogonal right axis, got {basisX.Right}");
        Vector3 boundsCenterX = new(2f, 14f, 0f);
        float behindDistX = Vector3.Dot(boundsCenterX - basisX.Center, basisX.Forward);
        Assert.True(behindDistX >= 0.50f, $"Expected sphere center behind face along -Forward (>=0.50), got {behindDistX:F3}");

        // 2. Standard -Z face quad rotated by scene.World (+90 deg Y rotation)
        var vertsZ = new SceneVertex[]
        {
            new(new(-1f, 13f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new( 1f, 13f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new( 1f, 15f, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new(-1f, 15f, 0f), -Vector3.UnitZ, new(0, 0)),
        };
        var rotWorld = Matrix4x4.CreateRotationY(MathF.PI * 0.5f);
        var snapRot = new SceneSnapshot(vertsZ, idx, faceMat, [], rotWorld, cam, Vector3.UnitY);

        var basisRot = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(snapRot, [0]);
        Vector3 expectedFwd = Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitZ, rotWorld));
        Vector3 expectedBoundsCenter = Vector3.Transform(new Vector3(0f, 14f, 0f), rotWorld);
        Assert.True(Vector3.Dot(basisRot.Forward, expectedFwd) > 0.99f, $"Expected world-rotated face forward {expectedFwd}, got {basisRot.Forward}");
        float behindDistRot = Vector3.Dot(expectedBoundsCenter - basisRot.Center, expectedFwd);
        Assert.True(behindDistRot >= 0.50f, $"Expected world-rotated sphere center behind face (>=0.50), got {behindDistRot:F3}");
    }

    [Fact]
    public void FaceAndFacialDetailOmitContactShadowFlagAndOnlyBrowsAndLashesParticipateInOverHair()
    {
        foreach (var shielded in new[] { MaterialSemanticRole.Face, MaterialSemanticRole.Eye, MaterialSemanticRole.Eyebrow, MaterialSemanticRole.Eyelash })
        {
            var flags = ModernV2SceneAnalyzer.BuildSemanticFlags(shielded, isTranslucent: false);
            Assert.Equal(ModernV2SemanticFlags.None, flags & ModernV2SemanticFlags.AllowContactShadow);
            Assert.NotEqual(ModernV2SemanticFlags.None, flags & ModernV2SemanticFlags.IsFaceOrEye);
            Assert.NotEqual(ModernV2SemanticFlags.None, flags & ModernV2SemanticFlags.ShieldSsao);
        }

        foreach (var grounded in new[] { MaterialSemanticRole.Body, MaterialSemanticRole.Hair, MaterialSemanticRole.Skin, MaterialSemanticRole.Cloth, MaterialSemanticRole.Stage })
        {
            var flags = ModernV2SceneAnalyzer.BuildSemanticFlags(grounded, isTranslucent: false);
            Assert.NotEqual(ModernV2SemanticFlags.None, flags & ModernV2SemanticFlags.AllowContactShadow);
        }

        var scleraCn = MaterialSemanticClassifier.Resolve(new SceneMaterial("眼白", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f), new OriginalFrameMaterialFlags(true, true, false));
        var scleraJp = MaterialSemanticClassifier.Resolve(new SceneMaterial("白目", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f), new OriginalFrameMaterialFlags(true, true, false));
        Assert.Equal(MaterialSemanticRole.Eye, scleraCn);
        Assert.Equal(MaterialSemanticRole.Eye, scleraJp);
        Assert.False(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(scleraCn));
        Assert.False(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(scleraJp));
        Assert.True(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Eyebrow));
        Assert.True(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Eyelash));

        // End-to-end check with coarse V1 D3D12CharacterMaterialRoleGuess -> D3D12SurfaceStyleMap.StylizedRoles:
        // "眉毛"/"眉睫" map to coarse Face and "睫毛"/"まつ毛" map to coarse Eye, yet ModernV2SceneAnalyzer.ResolveSemanticRole
        // MUST preserve fine Eyebrow/Eyelash roles before passing baseRole into V2 style plugins while keeping "眼白"/"白目" as Eye!
        (string Name, D3D12CharacterMaterialRole ExpectedCoarse, MaterialSemanticRole ExpectedV2)[] cases =
        [
            ("眉毛", D3D12CharacterMaterialRole.Face, MaterialSemanticRole.Eyebrow),
            ("眉睫", D3D12CharacterMaterialRole.Face, MaterialSemanticRole.Eyebrow),
            ("eyebrow", D3D12CharacterMaterialRole.Face, MaterialSemanticRole.Eyebrow),
            ("睫毛", D3D12CharacterMaterialRole.Eye, MaterialSemanticRole.Eyelash),
            ("まつ毛", D3D12CharacterMaterialRole.Eye, MaterialSemanticRole.Eyelash),
            ("まつげ", D3D12CharacterMaterialRole.Eye, MaterialSemanticRole.Eyelash),
            ("eyelash", D3D12CharacterMaterialRole.Eye, MaterialSemanticRole.Eyelash),
            ("眼白", D3D12CharacterMaterialRole.Eye, MaterialSemanticRole.Eye),
            ("白目", D3D12CharacterMaterialRole.Eye, MaterialSemanticRole.Eye),
            ("顔", D3D12CharacterMaterialRole.Face, MaterialSemanticRole.Face),
            ("前髪", D3D12CharacterMaterialRole.Hair, MaterialSemanticRole.Hair),
        ];
        var guessedRoles = cases.Select(c => D3D12CharacterMaterialRoleGuess.Guess(c.Name)).ToArray();
        var styleMap = new D3D12SurfaceStyleMap(Enumerable.Repeat("star-rail", cases.Length))
        {
            StylizedRoles = guessedRoles,
        };
        var defaultFlags = new OriginalFrameMaterialFlags(true, true, false);
        for (int i = 0; i < cases.Length; i++)
        {
            Assert.Equal(cases[i].ExpectedCoarse, guessedRoles[i]);
            var mat = new SceneMaterial(cases[i].Name, 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f);
            var resolved = ModernV2SceneAnalyzer.ResolveSemanticRole(mat, defaultFlags, styleMap, i);
            Assert.Equal(cases[i].ExpectedV2, resolved);
        }
    }

    [Fact]
    public void ComputeFaceBasisWorldMatchesDualQuaternionQdefAndSdefDeferredSkinning()
    {
        var restCenter = new Vector3(0f, 15f, 0f);
        var restVerts = new SceneVertex[]
        {
            new(restCenter + new Vector3(-0.5f, -0.5f, 0f), -Vector3.UnitZ, new(0f, 1f)),
            new(restCenter + new Vector3( 0.5f, -0.5f, 0f), -Vector3.UnitZ, new(1f, 1f)),
            new(restCenter + new Vector3( 0.5f,  0.5f, 0f), -Vector3.UnitZ, new(1f, 0f)),
            new(restCenter + new Vector3(-0.5f,  0.5f, 0f), -Vector3.UnitZ, new(0f, 0f)),
        };
        uint[] indices = [0, 2, 1, 0, 3, 2];
        var faceMat = new SceneMaterial("FaceSkin", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f);
        var restSnap = new SceneSnapshot(restVerts, indices, [faceMat]);

        // 1. QDEF with all 4 influences (Bones 2 & 3 dominate) and antipodal sign on Bone 3.
        // SkinMatrices are left Identity so any linear-matrix fallback fails immediately.
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
        var t = new Vector3(4f, 2f, -6f);
        var qDual = new Quaternion(t.X, t.Y, t.Z, 0f) * q * 0.5f;
        var qdefBindings = Enumerable.Repeat(
            new SceneSkinBinding(SceneSkinKind.Qdef, 0, 1, 2, 3, new Vector4(0.15f, 0.15f, 0.35f, 0.35f)),
            4).ToArray();
        var qdefModel = new SceneSkinningModel(restVerts, qdefBindings, [], boneCount: 4);
        var qdefDeformation = new SceneDeformation(
            qdefModel,
            [Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity, Matrix4x4.Identity],
            [],
            [q, q, q, -q],
            [qDual, qDual, qDual, -qDual],
            null,
            static () => throw new InvalidOperationException("Must not materialize CPU reference."));
        var qdefDeferred = restSnap.WithDeferredDeformation(qdefDeformation);

        var (qCenter, qForward, _) = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(qdefDeferred, [0]);
        Vector3 expectedQForward = Vector3.Normalize(Vector3.Transform(-Vector3.UnitZ, q));
        // ComputeFaceBasisWorld offsets boundsCenter by -headForward * max(faceRadius * 0.55, 0.35); faceRadius=0.5 -> 0.35.
        Vector3 expectedQCenter = Vector3.Transform(restCenter, q) + t - expectedQForward * 0.35f;
        Assert.True(Vector3.Distance(expectedQCenter, qCenter) < 1e-3f, $"QDEF Center mismatch: expected={expectedQCenter}, actual={qCenter}");
        Assert.True(Vector3.Distance(expectedQForward, qForward) < 1e-3f, $"QDEF Forward mismatch: expected={expectedQForward}, actual={qForward}");
        Assert.False(qdefDeformation.IsMaterialized);

        // 2. SDEF with rotated SdefRotations and translated anchor SkinMatrices.
        var sdefBindings = Enumerable.Repeat(
            new SceneSkinBinding(SceneSkinKind.Sdef, 0, 1, -1, -1, new Vector4(0.5f, 0.5f, 0f, 0f)),
            4).ToArray();
        var sdefAnchors = Enumerable.Repeat(new SceneSdefBinding(restCenter, restCenter, restCenter), 4).ToArray();
        var sdefModel = new SceneSkinningModel(restVerts, sdefBindings, sdefAnchors, boneCount: 2);
        var sdefTrans = new Vector3(2f, -1f, 3f);
        var sdefMat = Matrix4x4.CreateTranslation(sdefTrans);
        var sdefDeformation = new SceneDeformation(
            sdefModel,
            [sdefMat, sdefMat],
            [q, q],
            [],
            [],
            null,
            static () => throw new InvalidOperationException("Must not materialize CPU reference."));
        var sdefDeferred = restSnap.WithDeferredDeformation(sdefDeformation);

        var (sCenter, sForward, _) = ModernV2SceneAnalyzer.ComputeFaceBasisWorld(sdefDeferred, [0]);
        Vector3 expectedSCenter = restCenter + sdefTrans - expectedQForward * 0.35f;
        Assert.True(Vector3.Distance(expectedSCenter, sCenter) < 1e-3f, $"SDEF Center mismatch: expected={expectedSCenter}, actual={sCenter}");
        Assert.True(Vector3.Distance(expectedQForward, sForward) < 1e-3f, $"SDEF Forward mismatch: expected={expectedQForward}, actual={sForward}");
        Assert.False(sdefDeformation.IsMaterialized);
    }

    private static (DxcShaderCompiler Compiler, string TempRoot) CreateIsolatedDxcCompiler()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "mda-v2-dxc-test-" + Guid.NewGuid().ToString("N")[..8]);
        return (new DxcShaderCompiler(DxcShaderCompiler.ResolveCompilerPath(), tempRoot), tempRoot);
    }

    private static void TryDeleteTemp(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private sealed class EmbeddedV2IncludeSource : IDxcIncludeSource
    {
        public bool TryResolveInclude(string normalizedPath, out string content)
            => ModernV2ShaderLibrary.TryReadEmbedded(normalizedPath, out content);
    }
}

/// <summary>
/// Serial D3D12 GPU verification suite for Modern V2 (M1-M4).
/// Tagged [Trait("Category", "Gpu")] so headless CI skips cleanly and local GPU runs execute serially.
/// </summary>
[Trait("Category", "Gpu")]
public sealed class ModernV2EngineGpuTests
{
    [Fact]
    public void ModernV2RendersFullM1ToM4PipelineWithPipelineLibraryCachingAndZeroDebugErrors()
    {
        string psoCacheDir = Path.Combine(Path.GetTempPath(), "mda-v2-pso-cache-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var scene = CreateAnimeCharacterAndStageTestScene();
            int coldStores;
            int warmHits;

            // Cold run: creates Modern V2 PSOs with zero StaticSamplers -> stored in ID3D12PipelineLibrary!
            using (var runtime1 = new D3D12GpuRuntime(psoCacheDir))
            using (var cache1 = new D3D12GpuCache(runtime1))
            using (var v2 = new ModernV2Renderer(runtime1, cache1))
            {
                Assert.True(v2.Capabilities.Supported);
                var result = RenderOnce(runtime1, cache1, v2, scene, 256, 192,
                    new ModernV2Options(ModernV2ToneMappingMode.GtUchimura),
                    bloom: new D3D12BloomOptions(Enabled: true, Threshold: 0.7f, SoftKnee: 0.25f, Intensity: 0.25f),
                    ssao: new ScreenSpaceAoOptions(Enabled: true, Strength: 0.5f, Radius: 1.0f));

                Assert.True(result.Stats.Active);
                Assert.False(result.Stats.UsedV1Fallback);
                Assert.True(result.Stats.PcsmActive);
                Assert.True(result.Stats.CsmCascadeCount >= 2);
                Assert.True(result.Stats.HairDepthPrePassActive);
                Assert.True(result.Stats.EyeOverHairStencilActive);
                Assert.True(result.Stats.SmoothNormalOutlineActive);
                Assert.True(result.Stats.ContactShadowActive);
                Assert.True(result.Stats.SemanticSsaoActive);
                Assert.True(result.Stats.SemanticDepthRimActive);
                Assert.True(result.Stats.HdrBloomActive);
                Assert.NotNull(result.Stats.RenderGraph);
                Assert.True(result.Stats.RenderGraph!.AliasingSavingsBytes > 0UL,
                    $"Expected intra-frame Placed Resource aliasing savings > 0, got {result.Stats.RenderGraph.AliasingSavingsBytes}");
                Assert.Contains(result.Pixels, static b => b != 0);

                coldStores = runtime1.PipelineLibrary.LibraryStores;
                Assert.True(coldStores >= 8, $"Expected >= 8 Modern V2 PSOs stored in PipelineLibrary (zero StaticSamplers), got {coldStores}.");
                AssertZeroDebugErrors(runtime1);
            }

            // Warm run in fresh D3D12GpuRuntime pointing to same disk PSO cache -> proves disk PSO library hits!
            using (var runtime2 = new D3D12GpuRuntime(psoCacheDir))
            using (var cache2 = new D3D12GpuCache(runtime2))
            using (var v2Warm = new ModernV2Renderer(runtime2, cache2))
            {
                Assert.True(runtime2.PipelineLibrary.LoadedFromDisk);
                var result2 = RenderOnce(runtime2, cache2, v2Warm, scene, 256, 192,
                    new ModernV2Options(ModernV2ToneMappingMode.GtUchimura),
                    bloom: new D3D12BloomOptions(Enabled: true, Threshold: 0.7f, SoftKnee: 0.25f, Intensity: 0.25f),
                    ssao: new ScreenSpaceAoOptions(Enabled: true, Strength: 0.5f, Radius: 1.0f));

                warmHits = runtime2.PipelineLibrary.LibraryHits;
                Assert.True(warmHits >= coldStores,
                    $"Expected warm PipelineLibrary hits ({warmHits}) >= cold stores ({coldStores}).");
                AssertZeroDebugErrors(runtime2);
            }
        }
        finally
        {
            try { if (Directory.Exists(psoCacheDir)) Directory.Delete(psoCacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ModernV2ToneMappingModesAndExposureProduceDistinctValidOutputs()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        var gt = RenderOnce(runtime, cache, v2, scene, 128, 96, new ModernV2Options(ModernV2ToneMappingMode.GtUchimura, ExposureEv: 0f));
        var pbr = RenderOnce(runtime, cache, v2, scene, 128, 96, new ModernV2Options(ModernV2ToneMappingMode.PbrNeutral, ExposureEv: 0f));
        var agx = RenderOnce(runtime, cache, v2, scene, 128, 96, new ModernV2Options(ModernV2ToneMappingMode.AgX, ExposureEv: 0f));
        var none = RenderOnce(runtime, cache, v2, scene, 128, 96, new ModernV2Options(ModernV2ToneMappingMode.None, ExposureEv: 0f));
        var bright = RenderOnce(runtime, cache, v2, scene, 128, 96, new ModernV2Options(ModernV2ToneMappingMode.GtUchimura, ExposureEv: 1.5f));

        Assert.NotEqual(gt.Pixels, agx.Pixels);
        Assert.NotEqual(gt.Pixels, none.Pixels);
        Assert.True(AverageLuma(bright.Pixels) > AverageLuma(gt.Pixels),
            $"Higher ExposureEv should increase brightness (bright={AverageLuma(bright.Pixels):F2}, base={AverageLuma(gt.Pixels):F2}).");
        Assert.True(AverageLuma(pbr.Pixels) > 1.0);
        AssertZeroDebugErrors(runtime);
    }

    [Fact]
    public void LinearHdrNativeTaaAndLanczosRenderScaleWorkEndToEndInModernV2()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);
        using var taa = new D3D12NativeTaaPass(runtime, cache);
        var renderScale = new D3D12RenderScalePass(runtime, cache);

        // Test 1: Linear FP16 HDR Native TAA (2 consecutive frames: reset then accumulate)
        for (int f = 0; f < 2; f++)
        {
            var jitter = D3D12TemporalHistory.Jitter(f);
            var ctx = runtime.Begin();
            try
            {
                var disp = CreateReadbackTarget(runtime, ctx, 128, 96);
                var vb = cache.Buffer(MemoryMarshal.AsBytes(scene.Surface.Snapshot.Vertices), ResourceStates.VertexAndConstantBuffer);
                var ib = cache.Buffer(MemoryMarshal.AsBytes(scene.Surface.Snapshot.Indices), ResourceStates.IndexBuffer);
                var res = v2.Record(ctx, scene, disp, 128, 96, vb, ib,
                    resetVelocityHistory: f == 0,
                    hdrUpscaleOrTaa: (hdr, inputs) => taa.RecordDirect(
                        ctx, hdr, inputs.Depth, Format.R32_Float, inputs.MotionVectors, inputs.ReactiveMask, jitter, f == 0).Output);
                ulong fence = runtime.Submit();
                v2.CommitFrame();
                taa.CommitHistory(fence);
                runtime.Wait(fence);
                Assert.True(res.Statistics.Active);
            }
            finally { runtime.Abort(); }
        }

        // Test 2: Lanczos-2 >1.0x Super-Resolution Downsampling in Linear FP16 HDR (192x144 -> 128x96)
        {
            var ctx = runtime.Begin();
            try
            {
                var disp = CreateReadbackTarget(runtime, ctx, 128, 96);
                var vb = cache.Buffer(MemoryMarshal.AsBytes(scene.Surface.Snapshot.Vertices), ResourceStates.VertexAndConstantBuffer);
                var ib = cache.Buffer(MemoryMarshal.AsBytes(scene.Surface.Snapshot.Indices), ResourceStates.IndexBuffer);
                var res = v2.Record(ctx, scene, disp, 192, 144, vb, ib,
                    hdrUpscaleOrTaa: (hdr, _) => renderScale.Record(ctx, hdr, 128, 96));
                byte[] pixels = ReadbackPixels(runtime, ctx, disp);
                Assert.Contains(pixels, static b => b != 0);
                Assert.True(res.Statistics.Active);
            }
            finally { runtime.Abort(); }
        }

        AssertZeroDebugErrors(runtime);
    }

    [Fact]
    public void ModernV2ThroughD3D12FrameRendererSupportsSmaaRcasRenderScalePluginAndEmptyScene()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        using var renderer = new D3D12FrameRenderer();
        Assert.True(renderer.QueryModernV2Capabilities().Supported);

        // 1. Full Modern V2 frame with SMAA + RCAS + Bloom + SSAO through D3D12FrameRenderer
        var opts = scene.Options! with
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            Antialiasing = FrameAntialiasing.Smaa1X,
            ScreenSpaceAo = new ScreenSpaceAoOptions(Enabled: true, Strength: 0.5f, Radius: 1.0f),
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura),
        };
        var frame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions, opts, scene.Materials, scene.Lighting);
        var rendered = renderer.Render(frame, 192, 144, new D3D12FrameRenderOptions
        {
            Bloom = new D3D12BloomOptions(Enabled: true, Threshold: 0.7f, SoftKnee: 0.25f, Intensity: 0.2f),
            Sharpening = new D3D12SharpeningOptions(Enabled: true, Sharpness: 0.4f),
        });
        Assert.Equal(192, rendered.Width);
        Assert.Equal(144, rendered.Height);
        Assert.Contains(rendered.Rgba, static b => b != 0);
        Assert.NotNull(renderer.ModernV2Statistics);
        Assert.True(renderer.ModernV2Statistics!.Active);
        Assert.False(renderer.ModernV2Statistics.UsedV1Fallback);
        Assert.True(renderer.ModernV2Statistics.RenderGraph!.AliasingSavingsBytes > 0UL);
        Assert.Empty(renderer.LastDebugMessages);

        // 2. >1.0x RenderScale (Lanczos-2 linear HDR downsampling) through D3D12FrameRenderer
        var supersampledFrame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions,
            opts with { Antialiasing = FrameAntialiasing.Off, RenderScale = 1.5f }, scene.Materials, scene.Lighting);
        var ssRendered = renderer.Render(supersampledFrame, 128, 96);
        Assert.Equal(128, ssRendered.Width);
        Assert.Equal(96, ssRendered.Height);
        Assert.Contains(ssRendered.Rgba, static b => b != 0);
        Assert.Empty(renderer.LastDebugMessages);

        // 3. Live V2 Style Plugin GPU execution (custom MdaV2EvaluateSurface + ByteAddressBuffer constant)
        var greenPluginSpec = new ModernV2PluginSurfaceShaderSpec(
            ModuleId: "gpu-test.green-boost",
            SurfaceHlslSource: """
                #include "ModernV2/SurfaceContract.hlsli"
                MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                {
                    MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                    float4 tint = MdaV2LoadPluginFloat4(drawData, 0u);
                    o.ColorLinear = max(tint.rgb, 0.0);
                    o.Alpha = 1.0;
                    return o;
                }
                """);
        var constBytesFace = new byte[16];
        MemoryMarshal.Write(constBytesFace, new Vector4(0.05f, 1.4f, 0.05f, 1.0f));
        var constBytesHair = new byte[16];
        MemoryMarshal.Write(constBytesHair, new Vector4(0.05f, 0.1f, 1.4f, 1.0f));
        renderer.ModernV2PluginStyles = new DelegateV2PluginProvider((_, role) => role switch
        {
            MaterialSemanticRole.Face => new ModernV2PluginMaterialDrawData(SurfaceShader: greenPluginSpec, ConstantBytes: constBytesFace),
            MaterialSemanticRole.Hair => new ModernV2PluginMaterialDrawData(SurfaceShader: greenPluginSpec, ConstantBytes: constBytesHair),
            _ => null,
        });
        try
        {
            var plainFrame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions,
                opts with { Antialiasing = FrameAntialiasing.Off, ScreenSpaceAo = null }, scene.Materials, scene.Lighting);
            var pluginOut = renderer.Render(plainFrame, 128, 96);
            // Second steady-state frame exercises zero-upload coalesced constant buffer reuse!
            var pluginOut2 = renderer.Render(plainFrame, 128, 96);
            Assert.Equal(pluginOut.Rgba, pluginOut2.Rgba);
            // Lower face (cheek/chin below bangs, y < 0.3 -> cy = 62) -> green slice!
            int cx = 64, cy = 62;
            int idx = (cy * 128 + cx) * 4;
            Assert.True(pluginOut.Rgba[idx + 1] > pluginOut.Rgba[idx] + 40 && pluginOut.Rgba[idx + 1] > pluginOut.Rgba[idx + 2] + 40,
                $"Expected live V2 plugin green slice on uncovered face pixel ({cx},{cy}), got RGBA=({pluginOut.Rgba[idx]},{pluginOut.Rgba[idx + 1]},{pluginOut.Rgba[idx + 2]},{pluginOut.Rgba[idx + 3]})");
            // FrontHair bangs (center y = 0.4 -> cy = 48) -> blue slice (proves per-material FirstElement offset in coalesced buffer!)
            int hx = 64, hy = 48;
            int hIdx = (hy * 128 + hx) * 4;
            Assert.True(pluginOut.Rgba[hIdx + 2] > pluginOut.Rgba[hIdx] + 40 && pluginOut.Rgba[hIdx + 2] > pluginOut.Rgba[hIdx + 1] + 40,
                $"Expected live V2 plugin blue slice on hair pixel ({hx},{hy}), got RGBA=({pluginOut.Rgba[hIdx]},{pluginOut.Rgba[hIdx + 1]},{pluginOut.Rgba[hIdx + 2]},{pluginOut.Rgba[hIdx + 3]})");
            Assert.Empty(renderer.LastDebugMessages);
        }
        finally
        {
            renderer.ModernV2PluginStyles = null;
        }

        // 4. Empty scene safety under Modern V2
        var emptySnap = SceneSnapshot.CreateEmpty(scene.Surface.Snapshot.Camera, Vector3.UnitY);
        var emptyFrame = new OriginalFrameScene(new OriginalStyleScene(emptySnap, []), null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2), []);
        var emptyOut = renderer.Render(emptyFrame, 64, 64);
        Assert.Equal(64 * 64 * 4, emptyOut.Rgba.Length);
        Assert.Empty(renderer.LastDebugMessages);
    }

    [Fact]
    public void ModernV2AnimeFeaturesAmbientConvergenceEyeOverHairAndTranslucentOutlineSafety()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        // 1. Dark-scene PMX Material.Ambient convergence: bright PMX Ambient=(0.95,0.95,0.95) in a dark room MUST darken when AmbientFloorConvergence=1.0 vs 0.0!
        var darkProfile = scene.Surface.Profile with
        {
            LightAmbient = new Vector3(0.02f, 0.02f, 0.03f),
            LightSpecular = new Vector3(0.04f, 0.04f, 0.04f),
        };
        var brightAmbMats = scene.Surface.Snapshot.Materials
            .Select(m => m with { Ambient = new Vector3(0.95f, 0.95f, 0.95f) })
            .ToArray();
        var darkSnap = new SceneSnapshot(
            scene.Surface.Snapshot.Vertices, scene.Surface.Snapshot.Indices, brightAmbMats,
            scene.Surface.Snapshot.Textures, scene.Surface.Snapshot.World, scene.Surface.Snapshot.Camera,
            Vector3.Normalize(new Vector3(0f, 0.2f, 1f))); // backlit so face is in shadow
        var darkLighting = new SceneLightingSnapshot([], settings: new SceneLightingSettings(EnvironmentStrength: 0.04f, ExposureEv: 0f));
        var darkScene = new OriginalFrameScene(
            new OriginalStyleScene(darkSnap, scene.Surface.Materials, darkProfile),
            scene.Outline, scene.OutlineOptions, scene.Options, scene.Materials, darkLighting);

        var legacyAmb = RenderOnce(runtime, cache, v2, darkScene, 128, 96,
            new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                LightingFeedback: new ModernV2LightingFeedbackOptions(AmbientFloorConvergence: 0.0f, DarkSceneAmbientFloor: 0.03f)));
        var convergedAmb = RenderOnce(runtime, cache, v2, darkScene, 128, 96,
            new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                LightingFeedback: new ModernV2LightingFeedbackOptions(AmbientFloorConvergence: 1.0f, DarkSceneAmbientFloor: 0.03f)));
        Assert.True(AverageLuma(convergedAmb.Pixels) < AverageLuma(legacyAmb.Pixels) - 8.0,
            $"Expected converged dark-scene ambient ({AverageLuma(convergedAmb.Pixels):F2}) to be significantly darker than raw PMX ambient ({AverageLuma(legacyAmb.Pixels):F2}).");

        // 2. Stencil Eye-over-Hair pass: Eye quad sits behind Hair bangs -> enabling stencil makes the blue eye bleed visibly over pink hair!
        var eyeOff = RenderOnce(runtime, cache, v2, scene, 128, 96,
            new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: false)));
        var eyeOn = RenderOnce(runtime, cache, v2, scene, 128, 96,
            new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: true)));
        Assert.False(eyeOff.Stats.EyeOverHairStencilActive);
        Assert.True(eyeOn.Stats.EyeOverHairStencilActive);
        Assert.NotEqual(eyeOff.Pixels, eyeOn.Pixels);

        // 3. Translucent material with DrawEnabled=true black outline MUST NOT be blackened by backface outline!
        // Sample the SheerVeil region on the right side of the frame (around x=90, y=62).
        int vx = 90, vy = 62;
        int vIdx = (vy * 128 + vx) * 4;
        double veilLuma = 0.2126 * eyeOn.Pixels[vIdx] + 0.7152 * eyeOn.Pixels[vIdx + 1] + 0.0722 * eyeOn.Pixels[vIdx + 2];
        Assert.True(veilLuma > 40.0,
            $"Translucent veil with enabled dark outline must not be blackened (sampled luma={veilLuma:F1}, RGBA=({eyeOn.Pixels[vIdx]},{eyeOn.Pixels[vIdx + 1]},{eyeOn.Pixels[vIdx + 2]},{eyeOn.Pixels[vIdx + 3]})).");

        AssertZeroDebugErrors(runtime);
    }

    [Fact]
    public void ModernV2ToneCurveGradingPreservesFullDynamicContrastAndAvoidsGrayFog()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        using var renderer = new D3D12FrameRenderer();

        // Dark background + bright lit face with 0-centered stylized ToneCurve (Contrast = 0.08, NOT 1.0!).
        var opts = scene.Options! with
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            BackgroundColor = new Vector4(0.04f, 0.05f, 0.07f, 1f),
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura, ExposureEv: 0.25f),
        };
        var frame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions, opts, scene.Materials, scene.Lighting);

        var stylizedToneCurve = new D3D12ToneCurveOptions(
            Enabled: true,
            Contrast: 0.08f,
            Shoulder: 0.20f,
            Saturation: 1.04f,
            ShadowTint: new Vector3(0.98f, 0.99f, 1.02f),
            HighlightTint: new Vector3(1.02f, 1.01f, 0.99f));

        var graded = renderer.Render(frame, 128, 96, new D3D12FrameRenderOptions { ToneCurve = stylizedToneCurve });
        double minLuma = 255.0, maxLuma = 0.0;
        for (int i = 0; i < graded.Rgba.Length; i += 4)
        {
            double l = 0.2126 * graded.Rgba[i] + 0.7152 * graded.Rgba[i + 1] + 0.0722 * graded.Rgba[i + 2];
            if (l < minLuma) minLuma = l;
            if (l > maxLuma) maxLuma = l;
        }

        Assert.True(maxLuma > 180.0, $"ToneCurve grading must preserve bright highlights (>180), got maxLuma={maxLuma:F1}.");
        Assert.True(minLuma < 80.0, $"ToneCurve grading must preserve dark shadows (<80), got minLuma={minLuma:F1}.");
        Assert.True(maxLuma - minLuma > 120.0, $"ToneCurve grading collapsed dynamic range (min={minLuma:F1}, max={maxLuma:F1}).");
        Assert.Empty(renderer.LastDebugMessages);
    }

    [Fact]
    public void ModernV2ProducesZeroNanInfFirefliesWithDegenerateNormalsBacklitSpecularAndOutlines()
    {
        // Stress-test all NaN/Inf triggers: zero normals, exact backlit H = L + V == 0, outlines + DepthRim + SSAO + ContactShadow + Bloom.
        var baseScene = CreateAnimeCharacterAndStageTestScene();
        var origVerts = baseScene.Surface.Snapshot.Vertices.ToArray();
        // Inject degenerate zero-length normals on several face/hair vertices!
        for (int i = 0; i < origVerts.Length; i += 3)
            origVerts[i] = new SceneVertex(origVerts[i].Position, Vector3.Zero, origVerts[i].Uv);

        // Make albedo moderate (0.45) and backlit directly opposite view direction so legit pixels stay well below 245.
        var darkMats = baseScene.Surface.Snapshot.Materials
            .Select(m => m with { Diffuse = new Vector4(0.42f, 0.36f, 0.40f, m.Diffuse.W), Specular = new Vector3(0.8f), Shininess = 16f })
            .ToArray();
        var snap = new SceneSnapshot(
            origVerts, baseScene.Surface.Snapshot.Indices.ToArray(), darkMats,
            baseScene.Surface.Snapshot.Textures, Matrix4x4.Identity,
            baseScene.Surface.Snapshot.Camera,
            Vector3.UnitZ); // exact opposite of camera look-to-eye (-Z) -> L + V == 0!

        var opts = baseScene.Options! with
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            ScreenSpaceAo = new ScreenSpaceAoOptions(Enabled: true, Strength: 0.6f, Radius: 1.0f),
            ModernV2 = new ModernV2Options(
                ModernV2ToneMappingMode.GtUchimura,
                LightingFeedback: new ModernV2LightingFeedbackOptions(RimStrength: 0.5f)),
        };
        var frame = new OriginalFrameScene(
            new OriginalStyleScene(snap, baseScene.Surface.Materials, baseScene.Surface.Profile),
            baseScene.Outline, baseScene.OutlineOptions, opts, baseScene.Materials, baseScene.Lighting);

        using var renderer = new D3D12FrameRenderer();
        var rendered = renderer.Render(frame, 192, 144, new D3D12FrameRenderOptions
        {
            Bloom = new D3D12BloomOptions(Enabled: true, Threshold: 0.8f, SoftKnee: 0.25f, Intensity: 0.25f),
            DepthRim = new D3D12DepthRimOptions(Enabled: true, Strength: 0.6f),
        });

        int pureWhiteFireflies = 0;
        for (int i = 0; i < rendered.Rgba.Length; i += 4)
        {
            if (rendered.Rgba[i] == 255 && rendered.Rgba[i + 1] == 255 && rendered.Rgba[i + 2] == 255)
                pureWhiteFireflies++;
        }
        Assert.Equal(0, pureWhiteFireflies);
        Assert.Empty(renderer.LastDebugMessages);
    }

    [Fact]
    public void ModernV2SteadyStateBoundsCachingAvoidsPerFrameGeometryRescans()
    {
        // Build a 12,000-vertex mesh (Stage + Character) and render repeated frames (including camera-only changes).
        var verts = new List<SceneVertex>(12000);
        var indices = new List<uint>(18000);
        for (int q = 0; q < 3000; q++)
        {
            float gx = (q % 60 - 30) * 0.4f;
            float gy = (q / 60 - 25) * 0.4f;
            float gz = q < 2400 ? 4.0f : 0.0f;
            uint b = (uint)verts.Count;
            verts.Add(new(new(gx, gy, gz), -Vector3.UnitZ, new(0, 1)));
            verts.Add(new(new(gx + 0.35f, gy, gz), -Vector3.UnitZ, new(1, 1)));
            verts.Add(new(new(gx + 0.35f, gy + 0.35f, gz), -Vector3.UnitZ, new(1, 0)));
            verts.Add(new(new(gx, gy + 0.35f, gz), -Vector3.UnitZ, new(0, 0)));
            indices.AddRange([b, b + 2, b + 1, b, b + 3, b + 2]);
        }

        var materials = new[]
        {
            new SceneMaterial("StageMesh", 0, 2400 * 6, new(0.6f, 0.65f, 0.7f, 1f), Vector3.Zero, new(0.2f), 8f),
            new SceneMaterial("CharBody", 2400 * 6, 600 * 6, new(0.9f, 0.8f, 0.78f, 1f), Vector3.Zero, new(0.3f), 8f),
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.6f, 0.6f, 0.65f)),
            new OriginalStyleMaterialBinding(new(0.7f, 0.58f, 0.62f)),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(true, true, false) { UseSceneLighting = true, SemanticRole = MaterialSemanticRole.Stage },
            new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Body },
        };
        var camera = new SceneCamera(new(0, 0, -14f), Vector3.Zero, Vector3.UnitY, 10f, 0.1f, 80f, VerticalFovDegrees: 40f, LeftHanded: true);
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), materials, [], Matrix4x4.Identity, camera, Vector3.Normalize(new(0.4f, 0.7f, -0.8f)));
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2);
        var frame = new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, opts, flags);

        using var renderer = new D3D12FrameRenderer();
        // Warmup frame populates cached bounds + PSOs
        _ = renderer.Render(frame, 128, 96);

        var recordMs = new double[8];
        for (int i = 0; i < recordMs.Length; i++)
        {
            var camMoved = camera with { Eye = new Vector3(i * 0.05f, 0f, -14f) };
            var frameI = new OriginalFrameScene(frame.Surface, null, null, opts with { CameraOverride = camMoved }, flags);
            _ = renderer.Render(frameI, 128, 96);
            Assert.True(renderer.ModernV2Statistics?.Active == true);
            recordMs[i] = renderer.Statistics?.SceneRecordMilliseconds ?? 0.0;
        }
        Array.Sort(recordMs);
        double medianMs = recordMs[recordMs.Length / 2];
        Assert.True(medianMs < 10.0, $"Expected cached steady-state SceneRecordMilliseconds median < 10 ms, got {medianMs:F3} ms.");
        Assert.Empty(renderer.LastDebugMessages);
    }

    [Fact]
    public void ModernV2StraightAlphaWorksUnscaledAndScaledWithoutCrashOrDoubleUnpremultiply()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        // Remove opaque StageWall (quad 0) so corner pixels stay transparent (0,0,0,0) while Face & SheerVeil stay covered!
        var noStageFlags = scene.Materials.ToArray();
        noStageFlags[0] = noStageFlags[0] with { SurfaceEnabled = false };

        var straightOpts = scene.Options! with
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            AlphaOutput = FrameAlphaOutput.Straight,
            BackgroundColor = new Vector4(0f, 0f, 0f, 0f),
            Antialiasing = FrameAntialiasing.Off,
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura),
        };
        var unscaledFrame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions, straightOpts, noStageFlags, scene.Lighting);
        var scaledFrame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions, straightOpts with { RenderScale = 1.5f }, noStageFlags, scene.Lighting);
        var smaaRcasFrame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions, straightOpts with { Antialiasing = FrameAntialiasing.Smaa1X }, noStageFlags, scene.Lighting);

        using var renderer = new D3D12FrameRenderer();
        var unscaled = renderer.Render(unscaledFrame, 128, 96);
        Assert.Empty(renderer.LastDebugMessages);

        var scaled = renderer.Render(scaledFrame, 128, 96);
        Assert.Empty(renderer.LastDebugMessages);

        var smaaRcas = renderer.Render(smaaRcasFrame, 128, 96, new D3D12FrameRenderOptions
        {
            Sharpening = new D3D12SharpeningOptions(Enabled: true, Sharpness: 0.35f),
        });
        Assert.Empty(renderer.LastDebugMessages);

        // Corner background pixel (2, 2) must be pure transparent (0, 0, 0, 0) in all 3 modes.
        foreach (var img in new[] { unscaled, scaled, smaaRcas })
        {
            int bgIdx = (2 * 128 + 2) * 4;
            Assert.Equal(0, img.Rgba[bgIdx]);
            Assert.Equal(0, img.Rgba[bgIdx + 1]);
            Assert.Equal(0, img.Rgba[bgIdx + 2]);
            Assert.Equal(0, img.Rgba[bgIdx + 3]);
        }

        // Opaque face center (64, 62) must have alpha == 255 and consistent non-blown-out RGB across unscaled & scaled.
        int faceIdx = (62 * 128 + 64) * 4;
        Assert.Equal(255, unscaled.Rgba[faceIdx + 3]);
        Assert.Equal(255, scaled.Rgba[faceIdx + 3]);
        Assert.InRange(Math.Abs(unscaled.Rgba[faceIdx] - scaled.Rgba[faceIdx]), 0, 12);

        // Semi-transparent SheerVeil pixel (89, 82) strictly below Face (bottom y~76) over transparent background:
        // alpha ~ 0.45 (115), straight RGB must NOT be double-unpremultiplied (scaled vs unscaled RGB stay consistent!).
        int veilIdx = (82 * 128 + 89) * 4;
        Assert.InRange(unscaled.Rgba[veilIdx + 3], 80, 160);
        Assert.InRange(scaled.Rgba[veilIdx + 3], 80, 160);
        Assert.InRange(Math.Abs(unscaled.Rgba[veilIdx] - scaled.Rgba[veilIdx]), 0, 15);
        Assert.InRange(Math.Abs(unscaled.Rgba[veilIdx + 2] - scaled.Rgba[veilIdx + 2]), 0, 15);
    }

    [Fact]
    public void ModernV2SupportsRayGiMsaa4xSsaaAndBeforePostBeforeBloomHooks()
    {
        using var renderer = new D3D12FrameRenderer();

        // 1. Real RayGI in Modern V2: bright red wall next to a shadowed white receiver quad.
        {
            var verts = new List<SceneVertex>();
            var indices = new List<uint>();
            // Receiver white quad facing camera (-Z), shadowed from right-behind light (+Z)
            uint b0 = 0;
            verts.Add(new(new(-1.5f, -1.5f, 0f), -Vector3.UnitZ, new(0, 1)));
            verts.Add(new(new( 1.5f, -1.5f, 0f), -Vector3.UnitZ, new(1, 1)));
            verts.Add(new(new( 1.5f,  1.5f, 0f), -Vector3.UnitZ, new(1, 0)));
            verts.Add(new(new(-1.5f,  1.5f, 0f), -Vector3.UnitZ, new(0, 0)));
            indices.AddRange([b0, b0 + 2, b0 + 1, b0, b0 + 3, b0 + 2]);

            // Emissive bright red bounce wall positioned right in front of the receiver's right hemisphere (visible to bounce rays!)
            uint b1 = 4;
            verts.Add(new(new(1.2f, -2.0f, -2.5f), -Vector3.UnitX, new(0, 1)));
            verts.Add(new(new(1.2f, -2.0f,  0.5f), -Vector3.UnitX, new(1, 1)));
            verts.Add(new(new(1.2f,  2.0f,  0.5f), -Vector3.UnitX, new(1, 0)));
            verts.Add(new(new(1.2f,  2.0f, -2.5f), -Vector3.UnitX, new(0, 0)));
            indices.AddRange([b1, b1 + 1, b1 + 2, b1, b1 + 2, b1 + 3]);

            var mats = new[]
            {
                new SceneMaterial("WhiteReceiver", 0, 6, new(0.95f, 0.95f, 0.95f, 1f), Vector3.Zero, new(0.05f), 8f),
                new SceneMaterial("RedBounceWall", 6, 6, new(1.0f, 0.05f, 0.05f, 1f), Vector3.Zero, new(0.1f), 8f) { Emission = new(6.0f, 0.0f, 0.0f) },
            };
            var bindings = new[]
            {
                new OriginalStyleMaterialBinding(new(0.25f, 0.25f, 0.25f)),
                new OriginalStyleMaterialBinding(new(0.5f, 0.1f, 0.1f), DoubleSided: true),
            };
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(true, true, false) { UseSceneLighting = true, SemanticRole = MaterialSemanticRole.Body },
                new OriginalFrameMaterialFlags(false, false, false) { UseSceneLighting = true, SemanticRole = MaterialSemanticRole.Stage },
            };
            var cam = new SceneCamera(new(-0.5f, 0f, -5.0f), new(0f, 0f, 0f), Vector3.UnitY, 4f, 0.1f, 40f, VerticalFovDegrees: 40f, LeftHanded: true);
            var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [], Matrix4x4.Identity, cam, Vector3.Normalize(new(0f, 0.2f, 1f)));
            var v2Opts = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                LightingFeedback: new ModernV2LightingFeedbackOptions(AmbientFloorConvergence: 1.0f, ChromaticAmbientTintStrength: 1.0f, AmbientClampMaxBrightness: 2.0f, AmbientMaxSaturation: 1.0f));
            var baseFrame = new OriginalFrameScene(new OriginalStyleScene(snap, bindings, new OriginalStyleProfile(new(0.08f), new(0.08f), Matrix4x4.Identity)),
                null, null, new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = v2Opts }, flags);

            var giOff = renderer.Render(baseFrame, 96, 96);
            var giOn = renderer.Render(baseFrame, 96, 96, new D3D12FrameRenderOptions
            {
                RayGiOptions = new RayGiOptions(LightingMode.SoftwareRayTracing, SamplesPerPixel: 8, Strength: 1.8f, Denoiser: RayGiDenoiser.Off),
            });

            Assert.NotNull(renderer.RayGiStatistics);
            Assert.True(renderer.RayGiStatistics!.DispatchCount >= 1);
            Assert.Empty(renderer.LastDebugMessages);

            // Sample receiver center-right pixel (56, 48) facing the red bounce wall -> red channel MUST increase clearly!
            int pIdx = (48 * 96 + 56) * 4;
            int redDelta = giOn.Rgba[pIdx] - giOff.Rgba[pIdx];
            int blueDelta = giOn.Rgba[pIdx + 2] - giOff.Rgba[pIdx + 2];
            Assert.True(redDelta > 6 && redDelta > blueDelta + 4,
                $"Expected chromatic red RayGI bounce on receiver (giOff=({giOff.Rgba[pIdx]},{giOff.Rgba[pIdx + 1]},{giOff.Rgba[pIdx + 2]}), giOn=({giOn.Rgba[pIdx]},{giOn.Rgba[pIdx + 1]},{giOn.Rgba[pIdx + 2]})).");
        }

        // 2. Real MSAA 4x & Real SSAA (SpatialSamples = 4, including StraightAlpha!) on a diagonal high-contrast edge.
        {
            var diagVerts = new SceneVertex[]
            {
                new(new(-1.8f, -0.4f, 0f), -Vector3.UnitZ, new(0, 1)),
                new(new( 1.2f, -1.5f, 0f), -Vector3.UnitZ, new(1, 1)),
                new(new( 1.8f,  0.4f, 0f), -Vector3.UnitZ, new(1, 0)),
                new(new(-1.2f,  1.5f, 0f), -Vector3.UnitZ, new(0, 0)),
            };
            uint[] diagIdx = [0, 2, 1, 0, 3, 2];
            var diagMat = new[] { new SceneMaterial("DiagWhite", 0, 6, Vector4.One, Vector3.Zero, new(0.2f), 8f) };
            var diagBind = new[] { new OriginalStyleMaterialBinding(Vector3.One) };
            var diagFlags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Body } };
            var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 30f, VerticalFovDegrees: 40f, LeftHanded: true);
            var snap = new SceneSnapshot(diagVerts, diagIdx, diagMat, [], Matrix4x4.Identity, cam, Vector3.Normalize(new(0f, 0.2f, -1f)));
            var v2NoRim = new ModernV2Options(ModernV2ToneMappingMode.None,
                Shadow: new ModernV2ShadowOptions(EnableContactShadow: false),
                Features: new ModernV2FeatureOptions(EnableSemanticMaskedDepthRim: false));
            var baseOpts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new Vector4(0f, 0f, 0f, 1f), PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = v2NoRim };

            int CountIntermediateGrayPixels(byte[] rgba)
            {
                int count = 0;
                for (int i = 0; i < rgba.Length; i += 4)
                    if (rgba[i] > 10 && rgba[i] < 210) count++;
                return count;
            }

            var noAa = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, diagBind), null, null, baseOpts, diagFlags), 96, 96);
            var msaa4 = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, diagBind), null, null, baseOpts with { Antialiasing = FrameAntialiasing.Msaa4X }, diagFlags), 96, 96);
            Assert.Equal(4, renderer.Statistics!.MsaaSampleCount);
            Assert.Empty(renderer.LastDebugMessages);

            var ssaa4 = renderer.Render(new OriginalFrameScene(new OriginalStyleScene(snap, diagBind), null, null,
                baseOpts with { SpatialSamples = 4, AlphaOutput = FrameAlphaOutput.Straight, BackgroundColor = Vector4.Zero }, diagFlags), 96, 96);
            Assert.Equal(4, renderer.Statistics!.SpatialSamples);
            Assert.Equal(1, renderer.Statistics.SpatialResolveDrawCalls);
            Assert.Empty(renderer.LastDebugMessages);
            Assert.Equal(0, ssaa4.Rgba[3]); // Corner pixel transparent

            int noAaMid = CountIntermediateGrayPixels(noAa.Rgba);
            int msaaMid = CountIntermediateGrayPixels(msaa4.Rgba);
            int ssaaPartialAlpha = 0;
            for (int i = 0; i < ssaa4.Rgba.Length; i += 4)
                if (ssaa4.Rgba[i + 3] > 10 && ssaa4.Rgba[i + 3] < 245) ssaaPartialAlpha++;

            Assert.True(msaaMid > noAaMid + 20, $"Expected MSAA 4x to smooth diagonal edges (noAa={noAaMid}, msaa4={msaaMid}).");
            Assert.True(ssaaPartialAlpha > 20, $"Expected SSAA 4x straight-alpha to smooth silhouette coverage (partialAlpha={ssaaPartialAlpha}).");
        }

        // 3. BeforePostProcess (with 1x scene depth!) & BeforeBloom post-process plugin hooks in Modern V2.
        {
            var scene = CreateAnimeCharacterAndStageTestScene();
            const string beforePostShader = """
                float4 MdaEvaluatePostProcess(MdaPostProcessVSOut input) : SV_Target
                {
                    float4 c = MdaSampleSceneColor(input.Uv);
                    float d = MdaSampleSceneDepth(input.Uv);
                    // Tint covered foreground pixels green to prove 1x SceneDepth SRV is bound at BeforePostProcess!
                    if (d < 0.999)
                        return float4(c.r * 0.25, max(c.g, 0.85), c.b * 0.25, c.a);
                    return c;
                }
                """;
            const string beforeBloomShader = """
                float4 MdaEvaluatePostProcess(MdaPostProcessVSOut input) : SV_Target
                {
                    float4 c = MdaSampleSceneColor(input.Uv);
                    return float4(c.r + 0.35, c.g, c.b, c.a);
                }
                """;

            var stack = new D3D12PostProcessStackDescriptor([
                new D3D12PostProcessEffectDescriptor("v2-test.before-post", D3D12PostProcessHookPoint.BeforePostProcess, true, true,
                    [new D3D12PostProcessSubPassDescriptor("main", beforePostShader, "MdaEvaluatePostProcess")]),
                new D3D12PostProcessEffectDescriptor("v2-test.before-bloom", D3D12PostProcessHookPoint.BeforeBloom, true, false,
                    [new D3D12PostProcessSubPassDescriptor("main", beforeBloomShader, "MdaEvaluatePostProcess")]),
            ]);

            var plain = renderer.Render(scene, 96, 96);
            var hooked = renderer.Render(scene, 96, 96, new D3D12FrameRenderOptions { PostProcess = stack });
            Assert.True(renderer.Statistics!.PluginPostProcessDrawCalls >= 2);
            Assert.Empty(renderer.LastDebugMessages);
            Assert.NotEqual(plain.Rgba, hooked.Rgba);

            // Face center pixel (48, 48): green boosted by BeforePostProcess depth check & red boosted by BeforeBloom!
            int idx = (48 * 96 + 48) * 4;
            Assert.True(hooked.Rgba[idx + 1] > hooked.Rgba[idx + 2] + 40,
                $"Expected BeforePostProcess depth-aware green tint on face pixel, got RGBA=({hooked.Rgba[idx]},{hooked.Rgba[idx + 1]},{hooked.Rgba[idx + 2]},{hooked.Rgba[idx + 3]}).");
            Assert.True(hooked.Rgba[idx] > 100,
                $"Expected BeforeBloom red boost on face pixel, got RGBA=({hooked.Rgba[idx]},{hooked.Rgba[idx + 1]},{hooked.Rgba[idx + 2]},{hooked.Rgba[idx + 3]}).");
        }
    }

    [Fact]
    public void ModernV2ToonRampSamplingAndDoubleSidedCullingMatchV1Contract()
    {
        using var renderer = new D3D12FrameRenderer();
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 30f, VerticalFovDegrees: 40f, LeftHanded: true);
        var lightDir = Vector3.Normalize(new(0f, 0f, -1f));
        var v2Opts = new ModernV2Options(ModernV2ToneMappingMode.None,
            Shadow: new ModernV2ShadowOptions(EnableContactShadow: false),
            LightingFeedback: new ModernV2LightingFeedbackOptions(AmbientFloorConvergence: 1.0f, DarkSceneAmbientFloor: 0.01f, TerminatorWarmBandStrength: 0f, ShadowHueShift: 0f, RimStrength: 0f),
            Features: new ModernV2FeatureOptions(EnableSemanticMaskedDepthRim: false));

        // 1. Authored Vertical MMD Toon (2x16: top v<0.5 = bright yellow, bottom v>=0.5 = deep blue) with (0, -1, 0, 1).
        var vertBytes = new byte[2 * 16 * 4];
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 2; x++)
            {
                int o = (y * 2 + x) * 4;
                bool topLit = y < 8;
                vertBytes[o] = topLit ? (byte)255 : (byte)30;
                vertBytes[o + 1] = topLit ? (byte)250 : (byte)40;
                vertBytes[o + 2] = topLit ? (byte)60 : (byte)230;
                vertBytes[o + 3] = 255;
            }
        var vertTex = new SceneTexture("vert-toon", 2, 16, vertBytes);

        // 2. 1D Horizontal CommonPreset Toon (256x1: left u=0 = dark red, right u=1 = bright cyan).
        var horizBytes = new byte[256 * 4];
        for (int x = 0; x < 256; x++)
        {
            int o = x * 4;
            bool rightLit = x >= 128;
            horizBytes[o] = rightLit ? (byte)50 : (byte)220;
            horizBytes[o + 1] = rightLit ? (byte)245 : (byte)35;
            horizBytes[o + 2] = rightLit ? (byte)255 : (byte)35;
            horizBytes[o + 3] = 255;
        }
        var horizTex = new SceneTexture("horiz-toon", 256, 1, horizBytes);

        // Left quad faces light (-Z -> lit); Right quad faces away (+Z, double-sided=false so flip normal only -> shadow).
        var verts = new SceneVertex[]
        {
            // Lit quad on left (x in [-1.8, -0.2])
            new(new(-1.8f, -1.0f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new(-0.2f, -1.0f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new(-0.2f,  1.0f, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new(-1.8f,  1.0f, 0f), -Vector3.UnitZ, new(0, 0)),
            // Shadowed quad on right (x in [0.2, 1.8], normal points +Z away from light)
            new(new( 0.2f, -1.0f, 0f),  Vector3.UnitZ, new(0, 1)),
            new(new( 1.8f, -1.0f, 0f),  Vector3.UnitZ, new(1, 1)),
            new(new( 1.8f,  1.0f, 0f),  Vector3.UnitZ, new(1, 0)),
            new(new( 0.2f,  1.0f, 0f),  Vector3.UnitZ, new(0, 0)),
        };
        uint[] idx = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];

        // Test vertical authored toon with ToonUvTransform = (0, -1, 0, 1)
        {
            var mats = new[] { new SceneMaterial("VertToonMat", 0, 12, Vector4.One, Vector3.Zero, Vector3.Zero, 8f,
                ToonTexture: 0, ToonUvTransform: new Vector4(0f, -1f, 0f, 1f)) };
            var snap = new SceneSnapshot(verts, idx, mats, [vertTex], Matrix4x4.Identity, cam, lightDir);
            var frame = new OriginalFrameScene(
                new OriginalStyleScene(snap, [new OriginalStyleMaterialBinding(Vector3.One)]),
                null, null,
                new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = v2Opts },
                [new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Body }]);
            var rendered = renderer.Render(frame, 128, 64);
            Assert.Empty(renderer.LastDebugMessages);

            int litIdx = (32 * 128 + 46) * 4;
            int shadIdx = (32 * 128 + 82) * 4;
            Assert.True(rendered.Rgba[litIdx] > 180 && rendered.Rgba[litIdx + 1] > 170 && rendered.Rgba[litIdx + 2] < 130,
                $"Vertical toon lit side must sample TOP yellow, got RGBA=({rendered.Rgba[litIdx]},{rendered.Rgba[litIdx + 1]},{rendered.Rgba[litIdx + 2]}).");
            Assert.True(rendered.Rgba[shadIdx + 2] > rendered.Rgba[shadIdx] + 60,
                $"Vertical toon shadow side must sample BOTTOM blue (not inverted!), got RGBA=({rendered.Rgba[shadIdx]},{rendered.Rgba[shadIdx + 1]},{rendered.Rgba[shadIdx + 2]}).");
        }

        // Test 1D horizontal CommonPreset toon (256x1)
        {
            var mats = new[] { new SceneMaterial("HorizToonMat", 0, 12, Vector4.One, Vector3.Zero, Vector3.Zero, 8f)
            {
                ToonRamp = new SceneToonRampMetadata(SceneToonSourceKind.CommonPreset, CommonToonIndex: 0, Texture: horizTex),
            } };
            var snap = new SceneSnapshot(verts, idx, mats, [], Matrix4x4.Identity, cam, lightDir);
            var frame = new OriginalFrameScene(
                new OriginalStyleScene(snap, [new OriginalStyleMaterialBinding(Vector3.One)]),
                null, null,
                new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = v2Opts },
                [new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Body }]);
            var rendered = renderer.Render(frame, 128, 64);
            Assert.Empty(renderer.LastDebugMessages);

            int litIdx = (32 * 128 + 46) * 4;
            int shadIdx = (32 * 128 + 82) * 4;
            Assert.True(rendered.Rgba[litIdx + 2] > rendered.Rgba[litIdx] + 60 && rendered.Rgba[litIdx + 1] > 160,
                $"Horizontal 1D toon lit side must sample RIGHT cyan, got RGBA=({rendered.Rgba[litIdx]},{rendered.Rgba[litIdx + 1]},{rendered.Rgba[litIdx + 2]}).");
            Assert.True(rendered.Rgba[shadIdx] > rendered.Rgba[shadIdx + 2] + 60,
                $"Horizontal 1D toon shadow side must sample LEFT red, got RGBA=({rendered.Rgba[shadIdx]},{rendered.Rgba[shadIdx + 1]},{rendered.Rgba[shadIdx + 2]}).");
        }

        // Test Defect #4: binding.DoubleSided on an opaque back-facing quad!
        {
            // Reverse winding (0,1,2, 0,2,3) -> back-facing toward camera at -Z!
            var backVerts = new SceneVertex[]
            {
                new(new(-1.0f, -1.0f, 0f),  Vector3.UnitZ, new(0, 1)),
                new(new( 1.0f, -1.0f, 0f),  Vector3.UnitZ, new(1, 1)),
                new(new( 1.0f,  1.0f, 0f),  Vector3.UnitZ, new(1, 0)),
                new(new(-1.0f,  1.0f, 0f),  Vector3.UnitZ, new(0, 0)),
            };
            uint[] backIdx = [0, 1, 2, 0, 2, 3];
            var mats = new[] { new SceneMaterial("DoubleSidedOpaque", 0, 6, new(0.2f, 0.95f, 0.3f, 1f), Vector3.Zero, new(0.3f), 8f) };
            var snap = new SceneSnapshot(backVerts, backIdx, mats, [], Matrix4x4.Identity, cam, lightDir);
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new Vector4(0f, 0f, 0f, 1f), PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = v2Opts };
            var matFlags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth } };

            var singleSided = renderer.Render(new OriginalFrameScene(
                new OriginalStyleScene(snap, [new OriginalStyleMaterialBinding(new(0.6f), DoubleSided: false)]), null, null, opts, matFlags), 64, 64);
            var doubleSided = renderer.Render(new OriginalFrameScene(
                new OriginalStyleScene(snap, [new OriginalStyleMaterialBinding(new(0.6f), DoubleSided: true)]), null, null, opts, matFlags), 64, 64);
            Assert.Empty(renderer.LastDebugMessages);

            int cIdx = (32 * 64 + 32) * 4;
            Assert.Equal(0, singleSided.Rgba[cIdx + 1]);
            Assert.True(doubleSided.Rgba[cIdx + 1] > 140,
                $"Expected opaque DoubleSided=true backface to render green, got RGBA=({doubleSided.Rgba[cIdx]},{doubleSided.Rgba[cIdx + 1]},{doubleSided.Rgba[cIdx + 2]}).");
        }
    }

    [Fact]
    public void ModernV2HdrBloomDoesNotBloomLitDiffuseWhiteWhileBloomingTrueEmissives()
    {
        using var renderer = new D3D12FrameRenderer();
        var verts = new SceneVertex[]
        {
            new(new(-0.8f, -0.8f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new( 0.8f, -0.8f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new( 0.8f,  0.8f, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new(-0.8f,  0.8f, 0f), -Vector3.UnitZ, new(0, 0)),
        };
        uint[] idx = [0, 2, 1, 0, 3, 2];
        var cam = new SceneCamera(new(0, 0, -5f), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 30f, VerticalFovDegrees: 40f, LeftHanded: true);
        var lightDir = Vector3.Normalize(new(0f, 0f, -1f));
        var v2Opts = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
            Shadow: new ModernV2ShadowOptions(EnableContactShadow: false),
            Features: new ModernV2FeatureOptions(EnableSemanticMaskedDepthRim: false));
        var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: new Vector4(0f, 0f, 0f, 1f), PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = v2Opts };
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Face } };
        var bloomOpts = new D3D12BloomOptions(Enabled: true, Threshold: 0.80f, SoftKnee: 0.50f, Intensity: 0.65f);

        // 1. Ordinary lit white diffuse (Emission = 0): must stay crisp without blooming into surrounding black background!
        var diffuseSnap = new SceneSnapshot(verts, idx,
            [new SceneMaterial("WhiteFace", 0, 6, Vector4.One, Vector3.Zero, new(0.5f), 8f)], [], Matrix4x4.Identity, cam, lightDir);
        var diffuseOut = renderer.Render(new OriginalFrameScene(
            new OriginalStyleScene(diffuseSnap, [new OriginalStyleMaterialBinding(new(0.7f))]), null, null, opts, flags),
            128, 128, new D3D12FrameRenderOptions { Bloom = bloomOpts });
        Assert.Empty(renderer.LastDebugMessages);

        // 2. True HDR Emissive (Emission = (4, 3, 1)): must cast a clear bloom halo into surrounding black background!
        var emissiveSnap = new SceneSnapshot(verts, idx,
            [new SceneMaterial("EmissiveCrystal", 0, 6, Vector4.One, Vector3.Zero, new(0.2f), 8f) { Emission = new(4.5f, 3.0f, 1.0f) }], [], Matrix4x4.Identity, cam, lightDir);
        var emissiveOut = renderer.Render(new OriginalFrameScene(
            new OriginalStyleScene(emissiveSnap, [new OriginalStyleMaterialBinding(new(0.7f))]), null, null, opts,
            [new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Body }]),
            128, 128, new D3D12FrameRenderOptions { Bloom = bloomOpts });
        Assert.Empty(renderer.LastDebugMessages);

        // Sample black background pixel ~8px outside the right edge of the quad (quad occupies x in ~[36, 92]; sample x=100, y=64).
        int haloIdx = (64 * 128 + 100) * 4;
        Assert.True(diffuseOut.Rgba[haloIdx] <= 4 && diffuseOut.Rgba[haloIdx + 1] <= 4 && diffuseOut.Rgba[haloIdx + 2] <= 4,
            $"Lit diffuse white must NOT falsely bloom into black background, got halo RGBA=({diffuseOut.Rgba[haloIdx]},{diffuseOut.Rgba[haloIdx + 1]},{diffuseOut.Rgba[haloIdx + 2]}).");
        Assert.True(emissiveOut.Rgba[haloIdx] >= 20,
            $"True HDR emissive must cast visible bloom halo into background, got halo RGBA=({emissiveOut.Rgba[haloIdx]},{emissiveOut.Rgba[haloIdx + 1]},{emissiveOut.Rgba[haloIdx + 2]}).");
    }

    [Fact]
    public void ModernV2NativeTaaResetsHistoryWhenModernV2PluginStylesChanges()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        var taaOpts = scene.Options! with
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            Antialiasing = FrameAntialiasing.Taa,
        };
        var frame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions, taaOpts, scene.Materials, scene.Lighting);

        using var renderer = new D3D12FrameRenderer();
        var p1 = new DelegateV2PluginProvider((_, _) => null);
        var p2 = new DelegateV2PluginProvider((_, _) => null);

        renderer.ModernV2PluginStyles = p1;
        _ = renderer.Render(frame, 64, 64);
        Assert.True(renderer.LastNativeTaaReset);

        _ = renderer.Render(frame, 64, 64);
        Assert.False(renderer.LastNativeTaaReset);

        // Swapping ModernV2PluginStyles must invalidate NativeTaa history!
        renderer.ModernV2PluginStyles = p2;
        _ = renderer.Render(frame, 64, 64);
        Assert.True(renderer.LastNativeTaaReset);
        Assert.Equal("SurfaceStyleChanged", renderer.LastNativeTaaResetReason);
        Assert.Empty(renderer.LastDebugMessages);
    }

    [Fact]
    public void ModernV2StageFloorReceivesPcsmCharacterShadowAndUnclampedHdrPrimaryLight()
    {
        using var renderer = new D3D12FrameRenderer();
        var cam = new SceneCamera(new(0f, 0f, -9f), Vector3.Zero, Vector3.UnitY, 8f, 0.1f, 60f, VerticalFovDegrees: 42f, LeftHanded: true);
        // Light from upper-right-front casts character shadow onto lower-left of the Stage backdrop at z = +3.
        var lightDir = Vector3.Normalize(new Vector3(0.45f, 0.25f, -0.85f));

        var verts = new SceneVertex[]
        {
            // 0: Stage backdrop/floor receiver at z = +3.0
            new(new(-6f, -4f, 3f), -Vector3.UnitZ, new(0, 1)),
            new(new( 6f, -4f, 3f), -Vector3.UnitZ, new(1, 1)),
            new(new( 6f,  4f, 3f), -Vector3.UnitZ, new(1, 0)),
            new(new(-6f,  4f, 3f), -Vector3.UnitZ, new(0, 0)),
            // 1: Character body caster at z = 0.0
            new(new(-1.0f, -1.0f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new( 1.0f, -1.0f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new( 1.0f,  1.0f, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new(-1.0f,  1.0f, 0f), -Vector3.UnitZ, new(0, 0)),
        };
        uint[] idx = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];
        var mats = new[]
        {
            new SceneMaterial("StageBackdrop", 0, 6, new(0.82f, 0.84f, 0.88f, 1f), Vector3.Zero, new(0.25f), 8f),
            new SceneMaterial("CharBody", 6, 6, new(0.55f, 0.50f, 0.48f, 1f), Vector3.Zero, new(0.25f), 8f),
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.55f, 0.55f, 0.60f)),
            new OriginalStyleMaterialBinding(new(0.45f, 0.40f, 0.42f)),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(true, true, false) { UseSceneLighting = true, SemanticRole = MaterialSemanticRole.Stage },
            new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Body },
        };
        var snap = new SceneSnapshot(verts, idx, mats, [], Matrix4x4.Identity, cam, lightDir);

        // Disable Scene CSM so ONLY PCSM (with receiverBackExtension + MdaV2SampleStageShadow) can shadow the stage!
        var pcsmOnlyV2 = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            Shadow: new ModernV2ShadowOptions(EnablePerCharacterShadow: true, EnableSceneCsm: false, EnableContactShadow: false),
            Features: new ModernV2FeatureOptions(EnableSemanticMaskedDepthRim: false));
        var noShadowV2 = pcsmOnlyV2 with
        {
            Shadow = new ModernV2ShadowOptions(EnablePerCharacterShadow: false, EnableSceneCsm: false, EnableContactShadow: false),
        };

        var framePcsm = new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = pcsmOnlyV2 }, flags);
        var frameNoShad = new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = noShadowV2 }, flags);

        var imgPcsm = renderer.Render(framePcsm, 160, 120);
        Assert.Empty(renderer.LastDebugMessages);
        Assert.True(renderer.ModernV2Statistics?.PcsmActive == true);
        Assert.Equal(0, renderer.ModernV2Statistics?.CsmCascadeCount);

        var imgNoShad = renderer.Render(frameNoShad, 160, 120);
        Assert.Empty(renderer.LastDebugMessages);

        // Project world point (-1.6, -0.9, 3.0) in the character's PCSM cast shadow on the Stage backdrop (strictly outside character quad).
        // Camera at (0,0,-9), dist=12, halfH=12*tan(21°)=4.606, halfW=6.142 -> u=( -1.6/6.142 + 1 )*0.5 = 0.370 (x≈59), v=(1 - (-0.9/4.606))*0.5 = 0.598 (y≈72).
        int shIdx = (72 * 160 + 59) * 4;
        // Opposite lit Stage pixel at (+2.6, +0.6, 3.0) -> x≈114, y≈52.
        int litIdx = (52 * 160 + 114) * 4;
        double shLumaPcsm = 0.2126 * imgPcsm.Rgba[shIdx] + 0.7152 * imgPcsm.Rgba[shIdx + 1] + 0.0722 * imgPcsm.Rgba[shIdx + 2];
        double shLumaOff = 0.2126 * imgNoShad.Rgba[shIdx] + 0.7152 * imgNoShad.Rgba[shIdx + 1] + 0.0722 * imgNoShad.Rgba[shIdx + 2];
        double litLumaPcsm = 0.2126 * imgPcsm.Rgba[litIdx] + 0.7152 * imgPcsm.Rgba[litIdx + 1] + 0.0722 * imgPcsm.Rgba[litIdx + 2];

        Assert.True(shLumaOff - shLumaPcsm > 25.0,
            $"Expected Stage receiver to receive crisp PCSM character shadow (pcsmOff={shLumaOff:F1}, pcsmOn={shLumaPcsm:F1}).");
        Assert.True(litLumaPcsm - shLumaPcsm > 25.0,
            $"Expected clear contrast between lit stage ({litLumaPcsm:F1}) and PCSM-shadowed stage ({shLumaPcsm:F1}).");

        // Part B: Unclamped HDR primary light scaling — profile LightAmbient 0.88 MUST render strictly brighter than standard 0.602!
        var stdProfile = new OriginalStyleProfile(new Vector3(0.602f), new Vector3(0.602f), Matrix4x4.Identity);
        var hdrProfile = new OriginalStyleProfile(new Vector3(0.88f), new Vector3(0.88f), Matrix4x4.Identity);
        var frameStd = new OriginalFrameScene(new OriginalStyleScene(snap, bindings, stdProfile), null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = noShadowV2 }, flags);
        var frameHdr = new OriginalFrameScene(new OriginalStyleScene(snap, bindings, hdrProfile), null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = noShadowV2 }, flags);

        var imgStd = renderer.Render(frameStd, 160, 120);
        var imgHdr = renderer.Render(frameHdr, 160, 120);
        Assert.Empty(renderer.LastDebugMessages);

        // Center of Character body quad (80, 60) with mid-albedo 0.55
        int bodyIdx = (60 * 160 + 80) * 4;
        double bodyLumaStd = 0.2126 * imgStd.Rgba[bodyIdx] + 0.7152 * imgStd.Rgba[bodyIdx + 1] + 0.0722 * imgStd.Rgba[bodyIdx + 2];
        double bodyLumaHdr = 0.2126 * imgHdr.Rgba[bodyIdx] + 0.7152 * imgHdr.Rgba[bodyIdx + 1] + 0.0722 * imgHdr.Rgba[bodyIdx + 2];
        Assert.True(bodyLumaHdr > bodyLumaStd + 10.0,
            $"Expected unclamped HDR primary light (0.88) to be brighter than standard MMD (0.602): std={bodyLumaStd:F1}, hdr={bodyLumaHdr:F1}.");
    }

    [Fact]
    public void ModernV2TwoPassBilateralGtaoAndReciprocalDepthRimKeepFacesCleanAndPlanesRimFree()
    {
        using var renderer = new D3D12FrameRenderer();

        // 1. Steeply tilted flat character quad (left edge z=-1.0, right edge z=+1.0) + separate Stage quad on far right.
        var cam = new SceneCamera(new(0f, 0f, -6f), Vector3.Zero, Vector3.UnitY, 5f, 0.1f, 40f, VerticalFovDegrees: 42f, LeftHanded: true);
        var planeN = Vector3.Normalize(new Vector3(0.7071f, 0f, -0.7071f));
        var verts = new SceneVertex[]
        {
            // 0: Steeply tilted Character plane covering x in [-1.5, 0.6]
            new(new(-1.5f, -1.2f, -1.0f), planeN, new(0, 1)),
            new(new( 0.6f, -1.2f,  1.0f), planeN, new(1, 1)),
            new(new( 0.6f,  1.2f,  1.0f), planeN, new(1, 0)),
            new(new(-1.5f,  1.2f, -1.0f), planeN, new(0, 0)),
            // 1: Stage quad on far right (x in [1.1, 2.5]) — must NEVER receive DepthRim!
            new(new(1.1f, -1.2f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new(2.5f, -1.2f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new(2.5f,  1.2f, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new(1.1f,  1.2f, 0f), -Vector3.UnitZ, new(0, 0)),
        };
        uint[] idx = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];
        var mats = new[]
        {
            new SceneMaterial("TiltedBody", 0, 6, new(0.45f, 0.45f, 0.50f, 1f), Vector3.Zero, new(0.2f), 8f),
            new SceneMaterial("StageBlock", 6, 6, new(0.45f, 0.45f, 0.50f, 1f), Vector3.Zero, new(0.2f), 8f),
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.4f)),
            new OriginalStyleMaterialBinding(new(0.4f)),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Body },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
        };
        var snap = new SceneSnapshot(verts, idx, mats, [], Matrix4x4.Identity, cam, Vector3.Normalize(new(0.5f, 0.4f, -0.7f)));
        var v2Base = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            Shadow: new ModernV2ShadowOptions(EnablePerCharacterShadow: false, EnableSceneCsm: false, EnableContactShadow: true, ContactShadowStrength: 0.48f, ContactShadowLength: 0.45f),
            Features: new ModernV2FeatureOptions(EnableSemanticMaskedDepthRim: true, EnableSemanticMaskedSsao: true));

        var frameRimOff = new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new Vector4(0.02f, 0.02f, 0.03f, 1f), PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = v2Base with { Features = v2Base.EffectiveFeatures with { EnableSemanticMaskedDepthRim = false } },
                ScreenSpaceAo = new ScreenSpaceAoOptions(Enabled: true, Strength: 0.65f, Radius: 1.0f),
            }, flags);
        var frameRimOn = new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
                BackgroundColor: new Vector4(0.02f, 0.02f, 0.03f, 1f), PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = v2Base,
                ScreenSpaceAo = new ScreenSpaceAoOptions(Enabled: true, Strength: 0.65f, Radius: 1.0f),
            }, flags);

        var rimOff = renderer.Render(frameRimOff, 160, 120);
        Assert.Empty(renderer.LastDebugMessages);
        Assert.True(renderer.ModernV2Statistics?.SemanticSsaoActive == true);
        Assert.True(renderer.ModernV2Statistics?.ContactShadowActive == true);

        var rimOn = renderer.Render(frameRimOn, 160, 120, new D3D12FrameRenderOptions
        {
            DepthRim = new D3D12DepthRimOptions(Enabled: true, Strength: 0.75f, WidthPixels: 3.0f, DepthThreshold: 0.20f, LightBias: 0.0f),
        });
        Assert.Empty(renderer.LastDebugMessages);
        Assert.True(renderer.ModernV2Statistics?.SemanticDepthRimActive == true);

        // Scan row y = 60 across the tilted character quad (left half x in [10..95]):
        // find left-most & right-most covered character pixels; verify interior stays rim-free while silhouette gets crisp rim!
        int charLeft = -1, charRight = -1;
        for (int x = 5; x < 105; x++)
        {
            int o = (60 * 160 + x) * 4;
            if (rimOff.Rgba[o] > 40)
            {
                if (charLeft < 0) charLeft = x;
                charRight = x;
            }
        }
        Assert.True(charLeft >= 0 && charRight - charLeft >= 20, $"Expected tilted character quad span >= 20px, got [{charLeft}..{charRight}].");

        int interiorX = (charLeft + charRight) / 2;
        int intOff = (60 * 160 + interiorX) * 4;
        int interiorDelta = Math.Abs(rimOn.Rgba[intOff] - rimOff.Rgba[intOff]);
        Assert.True(interiorDelta <= 6,
            $"Expected reciprocal-depth EvalDepthJump to suppress false rim on steep tilted flat interior (delta={interiorDelta}).");

        int maxSilhouetteDelta = 0;
        for (int dx = 0; dx <= 3; dx++)
        {
            int lOff = (60 * 160 + (charLeft + dx)) * 4;
            int rOff = (60 * 160 + (charRight - dx)) * 4;
            maxSilhouetteDelta = Math.Max(maxSilhouetteDelta, rimOn.Rgba[lOff] - rimOff.Rgba[lOff]);
            maxSilhouetteDelta = Math.Max(maxSilhouetteDelta, rimOn.Rgba[rOff] - rimOff.Rgba[rOff]);
        }
        Assert.True(maxSilhouetteDelta >= 15,
            $"Expected crisp rim brightening along tilted character silhouette against background (maxDelta={maxSilhouetteDelta}).");

        // Stage quad on far right (x in [110..155]) MUST stay 100% immune to DepthRim!
        for (int x = 110; x < 155; x++)
        {
            int o = (60 * 160 + x) * 4;
            Assert.Equal(rimOff.Rgba[o], rimOn.Rgba[o]);
        }

        // 2. Semantic-shielded 2-pass bilateral GTAO keeps Face pixels spotless (exact match vs SSAO off)!
        var anime = CreateAnimeCharacterAndStageTestScene();
        var animeBaseOpts = anime.Options! with
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                Features: new ModernV2FeatureOptions(EnableSemanticMaskedSsao: true)),
        };
        var ssaoOffFrame = new OriginalFrameScene(anime.Surface, anime.Outline, anime.OutlineOptions,
            animeBaseOpts with { ScreenSpaceAo = null }, anime.Materials, anime.Lighting);
        var ssaoOnFrame = new OriginalFrameScene(anime.Surface, anime.Outline, anime.OutlineOptions,
            animeBaseOpts with { ScreenSpaceAo = new ScreenSpaceAoOptions(Enabled: true, Strength: 0.85f, Radius: 1.5f) }, anime.Materials, anime.Lighting);
        var ssaoOff = renderer.Render(ssaoOffFrame, 128, 96);
        var ssaoOn = renderer.Render(ssaoOnFrame, 128, 96);
        Assert.Empty(renderer.LastDebugMessages);

        // Uncovered Face center pixel (64, 62) must remain 100% shielded from bilateral GTAO!
        int faceIdx = (62 * 128 + 64) * 4;
        Assert.InRange(Math.Abs(ssaoOn.Rgba[faceIdx] - ssaoOff.Rgba[faceIdx]), 0, 1);
        Assert.InRange(Math.Abs(ssaoOn.Rgba[faceIdx + 1] - ssaoOff.Rgba[faceIdx + 1]), 0, 1);
        Assert.InRange(Math.Abs(ssaoOn.Rgba[faceIdx + 2] - ssaoOff.Rgba[faceIdx + 2]), 0, 1);
    }

    [Fact]
    public void ModernV2SceneAnalyzerExcludesScleraFromOverHairAndShieldsFaceFromContactShadowAnd3DPcsm()
    {
        // Build a character scene with Face, Sclera ("眼白", "白目"), Eyebrow, Eyelash, FrontHair bangs, and Body caster in front of Face.
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        void AddQuad(Vector3 center, float halfW, float halfH)
        {
            uint b = (uint)verts.Count;
            verts.Add(new(center + new Vector3(-halfW, -halfH, 0f), -Vector3.UnitZ, new(0, 1)));
            verts.Add(new(center + new Vector3( halfW, -halfH, 0f), -Vector3.UnitZ, new(1, 1)));
            verts.Add(new(center + new Vector3( halfW,  halfH, 0f), -Vector3.UnitZ, new(1, 0)));
            verts.Add(new(center + new Vector3(-halfW,  halfH, 0f), -Vector3.UnitZ, new(0, 0)));
            indices.AddRange([b, b + 2, b + 1, b, b + 3, b + 2]);
        }

        // 0: Face
        AddQuad(new(0f, 0.3f, 0f), 1.5f, 1.5f);
        // 1: Sclera CN ("眼白") behind bangs (lower-left)
        AddQuad(new(-0.55f, 0.55f, -0.04f), 0.30f, 0.20f);
        // 2: Sclera JP ("白目") behind bangs (lower-right)
        AddQuad(new(0.55f, 0.55f, -0.04f), 0.30f, 0.20f);
        // 3: Eyebrow behind bangs (upper-left)
        AddQuad(new(-0.55f, 1.15f, -0.04f), 0.35f, 0.14f);
        // 4: Eyelash behind bangs (upper-right)
        AddQuad(new(0.55f, 1.15f, -0.04f), 0.35f, 0.14f);
        // 5: FrontHair bangs covering y in [0.25, 1.55]
        AddQuad(new(0f, 0.90f, -0.30f), 1.4f, 0.65f);
        // 6: Floating Body occluder directly along light ray in front of lower Face (y in [-0.7, -0.3])
        AddQuad(new(0.5f, -0.1f, -0.80f), 0.25f, 0.25f);

        var mats = new[]
        {
            new SceneMaterial("Face", 0, 6, new(1.0f, 0.92f, 0.88f, 1f), Vector3.Zero, new(0.4f), 8f),
            new SceneMaterial("眼白", 6, 6, new(1.0f, 1.0f, 1.0f, 1f), Vector3.Zero, new(0.4f), 8f),
            new SceneMaterial("白目", 12, 6, new(1.0f, 1.0f, 1.0f, 1f), Vector3.Zero, new(0.4f), 8f),
            new SceneMaterial("Eyebrow_L", 18, 6, new(0.10f, 0.90f, 0.95f, 1f), Vector3.Zero, new(0.4f), 8f),
            new SceneMaterial("Eyelash_R", 24, 6, new(0.15f, 0.12f, 0.18f, 1f), Vector3.Zero, new(0.4f), 8f),
            new SceneMaterial("FrontHair", 30, 6, new(0.85f, 0.35f, 0.55f, 1f), Vector3.Zero, new(0.3f), 8f),
            new SceneMaterial("BodyCollar", 36, 6, new(0.40f, 0.45f, 0.65f, 1f), Vector3.Zero, new(0.3f), 8f),
        };
        var bindings = Enumerable.Repeat(new OriginalStyleMaterialBinding(new(0.65f, 0.55f, 0.60f)), mats.Length).ToArray();
        // Leave SemanticRole null on 眼白/白目 to prove classifier + analyzer end-to-end!
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Face },
            new OriginalFrameMaterialFlags(true, true, false),
            new OriginalFrameMaterialFlags(true, true, false),
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyelash },
            new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Hair },
            new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Body },
        };
        var cam = new SceneCamera(new(0f, 0.3f, -6.5f), new(0f, 0.3f, 0f), Vector3.UnitY, 5f, 0.1f, 50f, VerticalFovDegrees: 38f, LeftHanded: true);
        // Light from slightly right-top-front so BodyCollar (0.5, -0.1, -0.8) projects straight onto lower-center Face (0, -0.4, 0) in 3D PCSM!
        var lightDir = Vector3.Normalize(new Vector3(0.50f, 0.30f, -0.80f));
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [], Matrix4x4.Identity, cam, lightDir);
        var baseFrame = new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2), flags);

        // 1. Direct ModernV2SceneAnalyzer inspection: verify flags & EyeOverHairDraws membership.
        using (var runtime = new D3D12GpuRuntime())
        using (var cache = new D3D12GpuCache(runtime))
        using (var bindless = new ModernV2Bindless(runtime))
        using (var texMgr = new ModernV2TextureManager(runtime))
        {
            var analyzer = new ModernV2SceneAnalyzer(cache, texMgr);
            var ctx = runtime.Begin();
            try
            {
                bindless.BeginFrame();
                var prepared = analyzer.Prepare(ctx, baseFrame, ModernV2Options.Default, bindless, 128, 96, null, null);

                for (int idx = 0; idx <= 4; idx++)
                    Assert.Equal(ModernV2SemanticFlags.None, prepared.Materials[idx].SemanticFlags & ModernV2SemanticFlags.AllowContactShadow);
                Assert.NotEqual(ModernV2SemanticFlags.None, prepared.Materials[5].SemanticFlags & ModernV2SemanticFlags.AllowContactShadow);
                Assert.NotEqual(ModernV2SemanticFlags.None, prepared.Materials[6].SemanticFlags & ModernV2SemanticFlags.AllowContactShadow);

                Assert.DoesNotContain(1, prepared.EyeOverHairDraws); // 眼白 excluded
                Assert.DoesNotContain(2, prepared.EyeOverHairDraws); // 白目 excluded
                Assert.Contains(3, prepared.EyeOverHairDraws);       // Eyebrow included
                Assert.Contains(4, prepared.EyeOverHairDraws);       // Eyelash included

                // Also verify real ModernV2SceneAnalyzer.Prepare with coarse V1 D3D12SurfaceStyleMap.StylizedRoles
                // (mapping "眉毛"/"眉睫" -> Face and "まつげ"/"眼白"/"白目" -> Eye): brows & lashes MUST stay Eyebrow/Eyelash
                // and enter EyeOverHairDraws while sclera stays Eye and is excluded!
                var cjkMats = new[]
                {
                    new SceneMaterial("顔", 0, 6, new(1.0f, 0.92f, 0.88f, 1f), Vector3.Zero, new(0.4f), 8f),
                    new SceneMaterial("眼白", 6, 6, Vector4.One, Vector3.Zero, new(0.4f), 8f),
                    new SceneMaterial("白目", 12, 6, Vector4.One, Vector3.Zero, new(0.4f), 8f),
                    new SceneMaterial("眉毛", 18, 6, new(0.2f, 0.2f, 0.25f, 1f), Vector3.Zero, new(0.4f), 8f),
                    new SceneMaterial("眉睫", 24, 6, new(0.2f, 0.2f, 0.25f, 1f), Vector3.Zero, new(0.4f), 8f),
                    new SceneMaterial("まつげ", 30, 6, new(0.15f, 0.12f, 0.18f, 1f), Vector3.Zero, new(0.4f), 8f),
                    new SceneMaterial("前髪", 36, 6, new(0.85f, 0.35f, 0.55f, 1f), Vector3.Zero, new(0.3f), 8f),
                };
                var cjkFlags = Enumerable.Repeat(new OriginalFrameMaterialFlags(true, true, false), cjkMats.Length).ToArray();
                var cjkSnap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), cjkMats, [], Matrix4x4.Identity, cam, lightDir);
                var cjkFrame = new OriginalFrameScene(new OriginalStyleScene(cjkSnap, bindings), null, null, baseFrame.Options, cjkFlags);
                var coarseStyleMap = new D3D12SurfaceStyleMap(Enumerable.Repeat("star-rail", cjkMats.Length))
                {
                    StylizedRoles = cjkMats.Select(m => D3D12CharacterMaterialRoleGuess.Guess(m.Name)).ToArray(),
                };
                Assert.Equal(D3D12CharacterMaterialRole.Face, coarseStyleMap.StylizedRoles[3]); // 眉毛 -> coarse Face
                Assert.Equal(D3D12CharacterMaterialRole.Face, coarseStyleMap.StylizedRoles[4]); // 眉睫 -> coarse Face
                Assert.Equal(D3D12CharacterMaterialRole.Eye, coarseStyleMap.StylizedRoles[5]);  // まつげ -> coarse Eye

                var preparedCoarse = analyzer.Prepare(ctx, cjkFrame, ModernV2Options.Default, bindless, 128, 96, coarseStyleMap, null);
                Assert.Equal(MaterialSemanticRole.Face, preparedCoarse.Materials[0].CoreRole);
                Assert.Equal(MaterialSemanticRole.Eye, preparedCoarse.Materials[1].CoreRole);
                Assert.Equal(MaterialSemanticRole.Eye, preparedCoarse.Materials[2].CoreRole);
                Assert.Equal(MaterialSemanticRole.Eyebrow, preparedCoarse.Materials[3].CoreRole);
                Assert.Equal(MaterialSemanticRole.Eyebrow, preparedCoarse.Materials[4].CoreRole);
                Assert.Equal(MaterialSemanticRole.Eyelash, preparedCoarse.Materials[5].CoreRole);
                Assert.Equal(MaterialSemanticRole.Hair, preparedCoarse.Materials[6].CoreRole);

                Assert.Equal([3, 4, 5], preparedCoarse.EyeOverHairDraws); // ONLY 眉毛, 眉睫, まつげ; ZERO 眼白/白目!
            }
            finally { runtime.Abort(); }
        }

        // 2. Rendered pixel verification:
        //    (a) Sclera behind bangs does NOT bleed white onto FrontHair when EyeOverHairStencil=true, while Eyebrow DOES.
        //    (b) Face stays spotless & unaffected by 3D PCSM + ContactShadow cast from BodyCollar in front of it.
        using var renderer = new D3D12FrameRenderer();
        var eyeOffOpts = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            Shadow: new ModernV2ShadowOptions(EnablePerCharacterShadow: false, EnableSceneCsm: false, EnableHairOnFaceShadow: false, EnableContactShadow: false),
            Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: false, EnableSemanticMaskedDepthRim: false));
        var eyeOnWith3DShadowsOpts = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            Shadow: new ModernV2ShadowOptions(EnablePerCharacterShadow: true, EnableSceneCsm: false, EnableHairOnFaceShadow: false, EnableContactShadow: true, ContactShadowStrength: 0.85f),
            Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: true, EnableSemanticMaskedDepthRim: false));

        var imgOff = renderer.Render(
            new OriginalFrameScene(baseFrame.Surface, null, null, baseFrame.Options! with { ModernV2 = eyeOffOpts }, flags), 160, 120);
        var imgOn = renderer.Render(
            new OriginalFrameScene(baseFrame.Surface, null, null, baseFrame.Options! with { ModernV2 = eyeOnWith3DShadowsOpts }, flags), 160, 120);
        Assert.Empty(renderer.LastDebugMessages);
        Assert.True(renderer.ModernV2Statistics?.EyeOverHairStencilActive == true);
        Assert.True(renderer.ModernV2Statistics?.PcsmActive == true);
        Assert.True(renderer.ModernV2Statistics?.ContactShadowActive == true);

        // Camera (0, 0.3, -6.5) FOV=38° aspect=4/3:
        // Sclera CN (-0.55, 0.55, -0.04) behind bangs -> u≈0.409 (x≈65), v≈0.443 (y≈53): MUST match imgOff (ZERO white sclera bleed!)
        int scleraIdx = (53 * 160 + 65) * 4;
        Assert.InRange(Math.Abs(imgOn.Rgba[scleraIdx] - imgOff.Rgba[scleraIdx]), 0, 2);
        Assert.InRange(Math.Abs(imgOn.Rgba[scleraIdx + 1] - imgOff.Rgba[scleraIdx + 1]), 0, 2);

        // Eyebrow_L (-0.55, 1.15, -0.04, bright cyan) behind bangs -> u≈0.409 (x≈65), v≈0.307 (y≈37): MUST show cyan bleed over pink bangs!
        int browIdx = (37 * 160 + 65) * 4;
        Assert.True(imgOn.Rgba[browIdx + 1] > imgOff.Rgba[browIdx + 1] + 15,
            $"Expected Eyebrow_L cyan stencil bleed over bangs (off=({imgOff.Rgba[browIdx]},{imgOff.Rgba[browIdx + 1]},{imgOff.Rgba[browIdx + 2]}), on=({imgOn.Rgba[browIdx]},{imgOn.Rgba[browIdx + 1]},{imgOn.Rgba[browIdx + 2]})).");

        // Uncovered lower-center Face (0.0, -0.4, 0.0) right behind BodyCollar's 3D PCSM ray -> u=0.5 (x=80), v≈0.656 (y=79):
        // MUST stay identical (ZERO 3D PCSM polygon blotch and ZERO ContactShadow smudge on Face)!
        int lowerFaceIdx = (79 * 160 + 80) * 4;
        Assert.InRange(Math.Abs(imgOn.Rgba[lowerFaceIdx] - imgOff.Rgba[lowerFaceIdx]), 0, 1);
        Assert.InRange(Math.Abs(imgOn.Rgba[lowerFaceIdx + 1] - imgOff.Rgba[lowerFaceIdx + 1]), 0, 1);
        Assert.InRange(Math.Abs(imgOn.Rgba[lowerFaceIdx + 2] - imgOff.Rgba[lowerFaceIdx + 2]), 0, 1);
    }

    [Fact]
    public void ModernV2PrimaryLightColorFidelityAndMintHairToonShadowPreserveHue()
    {
        using var renderer = new D3D12FrameRenderer();
        var cam = new SceneCamera(new(0f, 0f, -6f), Vector3.Zero, Vector3.UnitY, 5f, 0.1f, 40f, VerticalFovDegrees: 40f, LeftHanded: true);

        // Two front-facing quads: Left = Porcelain Face, Right = Mint-Green Hair (or Body).
        var verts = new SceneVertex[]
        {
            new(new(-1.8f, -1.0f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new(-0.2f, -1.0f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new(-0.2f,  1.0f, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new(-1.8f,  1.0f, 0f), -Vector3.UnitZ, new(0, 0)),

            new(new( 0.2f, -1.0f, 0f), -Vector3.UnitZ, new(0, 1)),
            new(new( 1.8f, -1.0f, 0f), -Vector3.UnitZ, new(1, 1)),
            new(new( 1.8f,  1.0f, 0f), -Vector3.UnitZ, new(1, 0)),
            new(new( 0.2f,  1.0f, 0f), -Vector3.UnitZ, new(0, 0)),
        };
        uint[] idx = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];

        // Vertical MMD toon ramp matching classic cool-violet toon2 (top lit = 255, bottom shadow = (168, 174, 215)).
        var toonBytes = new byte[2 * 16 * 4];
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 2; x++)
            {
                int o = (y * 2 + x) * 4;
                bool lit = y < 8;
                toonBytes[o] = lit ? (byte)255 : (byte)168;
                toonBytes[o + 1] = lit ? (byte)255 : (byte)174;
                toonBytes[o + 2] = lit ? (byte)255 : (byte)215;
                toonBytes[o + 3] = 255;
            }
        var coolToonTex = new SceneTexture("cool-toon2", 2, 16, toonBytes);

        var mats = new[]
        {
            new SceneMaterial("Face", 0, 6, new(1.0f, 0.941f, 0.933f, 1f), Vector3.Zero, new(0.4f), 8f),
            new SceneMaterial("MintHair", 6, 6, new(167f / 255f, 203f / 255f, 183f / 255f, 1f), Vector3.Zero, new(0.4f), 8f, ToonTexture: 0),
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.85f, 0.78f, 0.78f)),
            new OriginalStyleMaterialBinding(new(168f / 255f, 174f / 255f, 215f / 255f)),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Face },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair },
        };
        var v2Opts = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            Shadow: new ModernV2ShadowOptions(EnablePerCharacterShadow: false, EnableSceneCsm: false, EnableContactShadow: false),
            Features: new ModernV2FeatureOptions(EnableSemanticMaskedDepthRim: false));
        var frameOpts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = v2Opts,
        };

        // 1. Mildly cool studio LightAmbient = (0.68, 0.68, 0.72): lit porcelain Face must NOT invert to cool purple (B > G)!
        var frontSnap = new SceneSnapshot(verts, idx, mats, [coolToonTex], Matrix4x4.Identity, cam, Vector3.Normalize(new(0f, 0.25f, -0.95f)));
        var coolStudioProfile = new OriginalStyleProfile(new Vector3(0.68f, 0.68f, 0.72f), new Vector3(0.68f, 0.68f, 0.72f), Matrix4x4.Identity);
        var studioImg = renderer.Render(
            new OriginalFrameScene(new OriginalStyleScene(frontSnap, bindings, coolStudioProfile), null, null, frameOpts, flags), 160, 120);
        Assert.Empty(renderer.LastDebugMessages);

        // Left quad center (x=48, y=60) = porcelain Face; Right quad center (x=112, y=60) = MintHair.
        int faceOff = (60 * 160 + 48) * 4;
        byte fR = studioImg.Rgba[faceOff], fG = studioImg.Rgba[faceOff + 1], fB = studioImg.Rgba[faceOff + 2];
        Assert.True(fB <= fG + 3 && fR > fB + 6,
            $"Porcelain face under mildly cool studio light must stay clean without purple cast (RGBA=({fR},{fG},{fB})).");

        // 2. Strong warm-red stage LightAmbient = (0.85, 0.25, 0.20): character MUST still reflect vivid stage light color!
        var redStageProfile = new OriginalStyleProfile(new Vector3(0.85f, 0.25f, 0.20f), new Vector3(0.85f, 0.25f, 0.20f), Matrix4x4.Identity);
        var redStageImg = renderer.Render(
            new OriginalFrameScene(new OriginalStyleScene(frontSnap, bindings, redStageProfile), null, null, frameOpts, flags), 160, 120);
        Assert.Empty(renderer.LastDebugMessages);

        byte rfR = redStageImg.Rgba[faceOff], rfG = redStageImg.Rgba[faceOff + 1], rfB = redStageImg.Rgba[faceOff + 2];
        Assert.True(rfR > rfB + 40,
            $"Strong colored stage light must still visibly tint character face (RGBA=({rfR},{rfG},{rfB})).");

        // 3. Mint-green Hair with cool-violet PMX toon2 in full shadow (backlit) under built-in mmd:
        //    must stay bright/readable and avoid double-cool-shifting beyond the authored toon2 baseline!
        var backSnap = new SceneSnapshot(verts, idx, mats, [coolToonTex], Matrix4x4.Identity, cam, Vector3.Normalize(new(0f, 0.25f, 0.95f)));
        var shadowImg = renderer.Render(
            new OriginalFrameScene(new OriginalStyleScene(backSnap, bindings, coolStudioProfile), null, null, frameOpts, flags), 160, 120);
        var noShiftOpts = frameOpts with
        {
            ModernV2 = v2Opts with
            {
                LightingFeedback = new ModernV2LightingFeedbackOptions(ShadowHueShift: 0f),
            },
        };
        var shadowNoShiftImg = renderer.Render(
            new OriginalFrameScene(new OriginalStyleScene(backSnap, bindings, coolStudioProfile), null, null, noShiftOpts, flags), 160, 120);
        Assert.Empty(renderer.LastDebugMessages);

        int hairOff = (60 * 160 + 112) * 4;
        byte hR = shadowImg.Rgba[hairOff], hG = shadowImg.Rgba[hairOff + 1], hB = shadowImg.Rgba[hairOff + 2];
        byte nsB = shadowNoShiftImg.Rgba[hairOff + 2];
        Assert.True(hG >= 130 && hB - hG <= 25,
            $"Mint-green hair with cool PMX toon in shadow must stay readable without excessive blue-gray shift (RGBA=({hR},{hG},{hB})).");
        Assert.True(Math.Abs(hB - nsB) <= 3,
            $"PMX-Toon material must attenuate global ShadowHueShift to prevent double blue-shift (B_default={hB}, B_noShift={nsB}).");
    }

    [Fact]
    public void Msaa_AtlasEdgeCannotSampleAnAdjacentUnusedTexel()
    {
        const int size = 64;
        var camera = new SceneCamera(new(0, 0, -4), Vector3.Zero, Vector3.UnitY, 4f, 0.1f, 80f, LeftHanded: true);
        // The left edge crosses pixel 16 to the right of its centre. MSAA
        // covers part of that pixel, but its centre extrapolates to u < 0.5.
        const float left = (16.625f - size / 2) * 4f / size;
        SceneVertex[] vertices =
        [
            new(new(left, -1, 0), -Vector3.UnitZ, new(0.5f, 1)),
            new(new(1, -1, 0), -Vector3.UnitZ, new(1, 1)),
            new(new(1, 1, 0), -Vector3.UnitZ, new(1, 0)),
            new(new(left, 1, 0), -Vector3.UnitZ, new(0.5f, 0)),
        ];
        var options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, false, false,
            BackgroundColor: Vector4.Zero, AlphaOutput: FrameAlphaOutput.Straight,
            Antialiasing: FrameAntialiasing.Msaa4X, PipelineMode: RenderPipelineMode.ModernV2);
        using var session = new D3D12FrameSession();
        RenderedFrame Capture(byte unused)
        {
            var atlas = new SceneTexture("atlas", 2, 1, [unused, unused, unused, 255, 255, 255, 255, 255]);
            var mesh = new SceneSnapshot(vertices, [0, 1, 2, 0, 2, 3],
                [new("quad", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1, 0)],
                [atlas], camera: camera, lightDirection: -Vector3.UnitZ);
            var surface = new OriginalStyleScene(mesh, [new(Vector3.One, DoubleSided: true)],
                new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp));
            return session.Capture(new OriginalFrameScene(surface, options: options), size, size);
        }

        var reference = Capture(255);
        var contrast = Capture(0);
        int edge = (size / 2 * size + 16) * 4;
        Assert.InRange(reference.Rgba[edge + 3], 1, 254);
        Assert.Equal(reference.Rgba[edge], contrast.Rgba[edge]);
        Assert.Equal(reference.Rgba, contrast.Rgba);
    }

    [Fact]
    public void SubpixelOutline_SingleSampleSlopeHasContinuousFractionalCoverage()
    {
        const int size = 64;
        var camera = new SceneCamera(new(0, 0, -4), Vector3.Zero, Vector3.UnitY, 4, 0.1f, 80f, LeftHanded: true);
        SceneVertex[] vertices =
        [
            new(new(-1, -1, 0), Vector3.UnitY, Vector2.Zero),
            new(new(-1, 0.25f, 0), Vector3.UnitY, Vector2.Zero),
            new(new(1, 0.75f, 0), Vector3.UnitY, Vector2.Zero),
            new(new(1, -1, 0), Vector3.UnitY, Vector2.Zero)
        ];
        var mesh = new SceneSnapshot(vertices, [0u, 1u, 2u, 0u, 2u, 3u, 2u, 1u, 0u, 3u, 2u, 0u],
            [new SceneMaterial("Cloth", 0, 12, Vector4.One, Vector3.Zero, Vector3.Zero, 1)],
            camera: camera, lightDirection: -Vector3.UnitZ);
        var surface = new OriginalStyleScene(mesh, [new OriginalStyleMaterialBinding(Vector3.One)]);
        var outline = new OriginalOutlineData(vertices.Select(v =>
            new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1, 0)).ToArray(),
            [new OriginalOutlineMaterial(0.5f, new(0, 0, 0, 1), DrawEnabled: true)]);
        var options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: Vector4.Zero, AlphaOutput: FrameAlphaOutput.Straight,
            Antialiasing: FrameAntialiasing.Off, PipelineMode: RenderPipelineMode.ModernV2);
        using var session = new D3D12FrameSession();
        RenderedFrame Render(float width) => session.Capture(new OriginalFrameScene(surface, outline,
            new(Vector4.One, Matrix4x4.Identity, camera.Eye, 30, width), options), size, size);
        var raw = Render(0);
        var fine = Render(0.5f);
        var regular = Render(1);
        // The oblique edge crosses a different fraction of each pixel.
        // Inspect the first exterior pixel in every column, excluding corners.
        for (int x = 18; x < 46; x++)
        {
            int first = Enumerable.Range(0, size).First(y => raw.Rgba[(y * size + x) * 4 + 3] != 0);
            int alpha = ((first - 1) * size + x) * 4 + 3;
            Assert.InRange(regular.Rgba[alpha], 1, 254);
            Assert.InRange(fine.Rgba[alpha], 1, regular.Rgba[alpha] - 1);
        }
    }

    [Fact]
    public void PerspectiveOutline_NearAxialNormalStaysWithinTheProjectedSilhouette()
    {
        // At z=0 the vertical span is eight units. This off-axis triangle occupies
        // x=[144,176], y=[48,80]. The tip normal changes almost only clip W.
        const int width = 256, height = 128;
        var camera = new SceneCamera(new(0, 0, -4), Vector3.Zero, Vector3.UnitY,
            8, 0.1f, 80f, VerticalFovDegrees: 90, LeftHanded: true);
        SceneVertex[] vertices =
        [
            new(new(1, -1, 0), -Vector3.UnitY, Vector2.Zero),
            new(new(1, 1, 0), Vector3.UnitY, Vector2.Zero),
            new(new(3, 0, 0), Vector3.Normalize(new Vector3(0.001f, 0, -1)), Vector2.Zero)
        ];
        // Both windings make the back-face hull visible independently of surface culling.
        var mesh = new SceneSnapshot(vertices, [0u, 1u, 2u, 2u, 1u, 0u],
            [new SceneMaterial("Cloth", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1)],
            camera: camera, lightDirection: -Vector3.UnitZ);
        var surface = new OriginalStyleScene(mesh, [new OriginalStyleMaterialBinding(Vector3.One)]);
        var outline = new OriginalOutlineData(vertices.Select(v =>
            new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1, 0)).ToArray(),
            [new OriginalOutlineMaterial(2, new(0, 0, 0, 1), DrawEnabled: true)]);
        var options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: Vector4.One, PipelineMode: RenderPipelineMode.ModernV2);
        using var session = new D3D12FrameSession();
        RenderedFrame Render(bool enabled) => session.Capture(new OriginalFrameScene(surface, outline,
            new(Vector4.One, Matrix4x4.Identity, camera.Eye, 90, 1, Eligible: enabled), options), width, height);
        var raw = Render(false);
        var ink = Render(true);
        int changed = 0;
        for (int i = 0; i < width * height; i++)
        {
            if (ink.Rgba[i * 4] == raw.Rgba[i * 4]) continue;
            changed++;
            Assert.InRange(i % width, 140, 180);
            Assert.InRange(i / width, 44, 84);
        }
        Assert.True(changed > 0);
    }

    [Fact]
    public void ModernV2PortraitOutlineRendersVisiblyAndRespectsInwardVertices()
    {
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        void AddCubeFace(Vector3 normal, Vector3 upHint)
        {
            Vector3 right = Vector3.Normalize(Vector3.Cross(normal, upHint));
            Vector3 up = Vector3.Normalize(Vector3.Cross(right, normal));
            uint baseIdx = (uint)verts.Count;
            verts.Add(new(normal - right - up, normal, new(0, 1)));
            verts.Add(new(normal + right - up, normal, new(1, 1)));
            verts.Add(new(normal + right + up, normal, new(1, 0)));
            verts.Add(new(normal - right + up, normal, new(0, 0)));
            indices.AddRange([baseIdx, baseIdx + 2, baseIdx + 1, baseIdx, baseIdx + 3, baseIdx + 2]);
        }

        AddCubeFace(-Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitX, Vector3.UnitY);
        AddCubeFace(-Vector3.UnitX, Vector3.UnitY);
        AddCubeFace( Vector3.UnitY, Vector3.UnitZ);
        AddCubeFace(-Vector3.UnitY, -Vector3.UnitZ);

        var vertsArr = verts.ToArray();
        var indicesArr = indices.ToArray();
        var tex = new SceneTexture("white", 2, 2, Enumerable.Repeat((byte)255, 16).ToArray());
        var mat = new SceneMaterial("BodyCoat", 0, indicesArr.Length, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var camera = new SceneCamera(new(0f, 0f, -18f), Vector3.Zero, Vector3.UnitY, 18f, 0.1f, 80f, VerticalFovDegrees: 25f, LeftHanded: true);
        var snap = new SceneSnapshot(vertsArr, indicesArr, [mat], [tex], Matrix4x4.Identity, camera, Vector3.Normalize(new(0.2f, 0.3f, -1f)))
            .WithSmoothNormals(SmoothNormalBaker.Bake(vertsArr, indicesArr));
        var bindings = new[] { new OriginalStyleMaterialBinding(new(0.95f, 0.95f, 0.95f)) };
        var outlineMats = new[] { new OriginalOutlineMaterial(1.0f, new(0.02f, 0.02f, 0.08f, 1f), DrawEnabled: true) };
        var outlineOpts = new OriginalOutlineOptions(new(0f, 0f, 0f, 1f), Matrix4x4.Identity, camera.Eye, 25f, 1.0f, Eligible: true);
        var v2Opts = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            LightingFeedback: new ModernV2LightingFeedbackOptions(RimStrength: 0f));
        var baseFrameOpts = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: new(0.96f, 0.96f, 0.96f, 1f),
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = v2Opts,
        };

        OriginalFrameScene BuildScene(OriginalOutlineVertexMode mode, float widthScale)
        {
            var oVerts = vertsArr.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, mode, 1f, 0)).ToArray();
            var outline = new OriginalOutlineData(oVerts, outlineMats);
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(false, false, false)
                {
                    SemanticRole = MaterialSemanticRole.Cloth,
                    OutlineWidthScale = widthScale,
                    CharacterOutlineStyle = new CharacterOutlineStyle(0.18f, new Vector4(0.02f, 0.02f, 0.08f, 1f), true),
                },
            };
            return new OriginalFrameScene(new OriginalStyleScene(snap, bindings), outline, outlineOpts, baseFrameOpts, flags);
        }

        static int CountDarkOutlinePixels(byte[] rgba)
        {
            int count = 0;
            for (int i = 0; i < rgba.Length; i += 4)
            {
                if (rgba[i] < 110 && rgba[i + 1] < 110 && rgba[i + 2] < 110)
                    count++;
            }
            return count;
        }

        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        var noOutline = RenderOnce(runtime, cache, v2, BuildScene(OriginalOutlineVertexMode.Expand, 0f), 256, 256, baseFrameOpts.ModernV2!);
        var withOutline = RenderOnce(runtime, cache, v2, BuildScene(OriginalOutlineVertexMode.Expand, 1f), 256, 256, baseFrameOpts.ModernV2!);
        var inwardOnly = RenderOnce(runtime, cache, v2, BuildScene(OriginalOutlineVertexMode.Inward, 1f), 256, 256, baseFrameOpts.ModernV2!);

        Assert.False(noOutline.Stats.SmoothNormalOutlineActive);
        Assert.True(withOutline.Stats.SmoothNormalOutlineActive);

        int darkNoOutline = CountDarkOutlinePixels(noOutline.Pixels);
        int darkWithOutline = CountDarkOutlinePixels(withOutline.Pixels);
        int darkInward = CountDarkOutlinePixels(inwardOnly.Pixels);

        Assert.True(darkWithOutline >= darkNoOutline + 60,
            $"Expected visible portrait-distance outline border pixels (>= {darkNoOutline + 60}), got {darkWithOutline} (baseline dark={darkNoOutline}).");
        Assert.True(darkInward <= darkNoOutline + 8,
            $"OriginalOutlineVertexMode.Inward must not extrude outward (inward dark={darkInward}, baseline dark={darkNoOutline}).");
        AssertZeroDebugErrors(runtime);
    }

    [Fact]
    public void ModernV2HairSpecularIsContinuousAcrossTiltedLocksAndBloomSafe()
    {
        // Build two adjacent front-facing Hair cards tilted symmetrically +-18 deg with Face anchor beneath them
        // so FaceCenterWorld is populated accurately and macro crown hair blending is exercised.
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        void AddQuad(Vector3 center, float halfW, float halfH, Vector3 n, Vector3 right, Vector3 up)
        {
            uint b = (uint)verts.Count;
            verts.Add(new(center - right * halfW - up * halfH, n, new(0, 1)));
            verts.Add(new(center + right * halfW - up * halfH, n, new(1, 1)));
            verts.Add(new(center + right * halfW + up * halfH, n, new(1, 0)));
            verts.Add(new(center - right * halfW + up * halfH, n, new(0, 0)));
            indices.AddRange([b, b + 2, b + 1, b, b + 3, b + 2]);
        }

        // Material 0: Face anchor around (0, 14, 0)
        AddQuad(new(0f, 14f, 0.3f), 0.9f, 0.9f, -Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY);
        // Material 1: Mint hair locks tilted across X/Z meeting cleanly at x=0 with rotated UVs
        Vector3 nL = Vector3.Normalize(new(-0.30f, 0.45f, -0.84f));
        Vector3 nR = Vector3.Normalize(new( 0.30f, 0.45f, -0.84f));
        Vector3 rL = Vector3.Normalize(new(0.84f, 0f, -0.30f));
        Vector3 rR = Vector3.Normalize(new(0.84f, 0f,  0.30f));
        float spanL = 0.45f / rL.X;
        float spanR = 0.45f / rR.X;
        AddQuad(new(-0.45f, 14.8f, 0f), spanL, 0.8f, nL, rL, Vector3.Normalize(Vector3.Cross(rL, nL)));
        AddQuad(new( 0.45f, 14.8f, 0f), spanR, 0.8f, nR, rR, Vector3.Normalize(Vector3.Cross(rR, nR)));

        var tex = new SceneTexture("mint", 2, 2, [195, 238, 222, 255, 195, 238, 222, 255, 195, 238, 222, 255, 195, 238, 222, 255]);
        var materials = new[]
        {
            new SceneMaterial("Face", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("FrontHair", 6, 12, Vector4.One, Vector3.Zero, new(0.95f), 24f, DiffuseTexture: 0),
        };
        var camera = new SceneCamera(new(0f, 14.5f, -6f), new(0f, 14.5f, 0f), Vector3.UnitY, 6f, 0.1f, 40f, VerticalFovDegrees: 30f, LeftHanded: true);
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), materials, [tex], Matrix4x4.Identity, camera, Vector3.Normalize(new(0.0f, 0.65f, -0.76f)));
        var bindings = new[] { new OriginalStyleMaterialBinding(new(0.8f, 0.7f, 0.7f)), new OriginalStyleMaterialBinding(new(0.6f, 0.8f, 0.75f)) };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Face },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair },
        };
        var baseOpts = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: new(0.1f, 0.12f, 0.16f, 1f),
            PipelineMode: RenderPipelineMode.ModernV2);
        var scene = new OriginalFrameScene(new OriginalStyleScene(snap, bindings), null, null, baseOpts, flags);

        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        var specOff = RenderOnce(runtime, cache, v2, scene, 192, 192,
            new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                LightingFeedback: new ModernV2LightingFeedbackOptions(HairAnisotropicSpecularStrength: 0f)));
        var specOn = RenderOnce(runtime, cache, v2, scene, 192, 192,
            new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                LightingFeedback: new ModernV2LightingFeedbackOptions(HairAnisotropicSpecularStrength: 0.75f)));

        int seamLeftX = 94, seamRightX = 98, yMid = 84;
        int idxL = (yMid * 192 + seamLeftX) * 4;
        int idxR = (yMid * 192 + seamRightX) * 4;
        double lumaL = 0.2126 * specOn.Pixels[idxL] + 0.7152 * specOn.Pixels[idxL + 1] + 0.0722 * specOn.Pixels[idxL + 2];
        double lumaR = 0.2126 * specOn.Pixels[idxR] + 0.7152 * specOn.Pixels[idxR + 1] + 0.0722 * specOn.Pixels[idxR + 2];
        double baseAvg = AverageLuma(specOff.Pixels);
        double litAvg = AverageLuma(specOn.Pixels);

        Assert.True(litAvg > baseAvg + 1.0, $"Expected visible hair highlight lift (off={baseAvg:F2}, on={litAvg:F2}).");
        Assert.True(Math.Abs(lumaL - lumaR) < 18.0, $"Expected smooth macro-crown transition across tilted hair lock seam (L={lumaL:F1}, R={lumaR:F1}).");
        int maxRgb = 0;
        for (int i = 0; i < specOn.Pixels.Length; i += 4)
        {
            maxRgb = Math.Max(maxRgb, Math.Max(specOn.Pixels[i], Math.Max(specOn.Pixels[i + 1], specOn.Pixels[i + 2])));
        }
        Assert.True(maxRgb <= 253, $"Pastel hair specular RGB must stay below clipping white after soft-knee compression (maxRgb={maxRgb}).");
        AssertZeroDebugErrors(runtime);
    }

    [Fact]
    public void ModernV2RayGiDefaultStrengthPreservesStageShadowContrast()
    {
        using var renderer = new D3D12FrameRenderer();

        var verts = new List<SceneVertex>();
        var indices = new List<uint>();

        // Lit-and-shadowed white stage quad at z=0 facing camera (-Z)
        verts.Add(new(new(-3.0f, -2.0f, 0f), -Vector3.UnitZ, new(0, 1)));
        verts.Add(new(new( 3.0f, -2.0f, 0f), -Vector3.UnitZ, new(1, 1)));
        verts.Add(new(new( 3.0f,  2.0f, 0f), -Vector3.UnitZ, new(1, 0)));
        verts.Add(new(new(-3.0f,  2.0f, 0f), -Vector3.UnitZ, new(0, 0)));
        indices.AddRange([0u, 2u, 1u, 0u, 3u, 2u]);

        // Overhead shadow caster outside camera frustum blocking sun onto bottom half (y < -0.2) of StageReceiver
        verts.Add(new(new(-3.5f, 1.7f, -2.2f), -Vector3.UnitZ, new(0, 1)));
        verts.Add(new(new( 3.5f, 1.7f, -2.2f), -Vector3.UnitZ, new(1, 1)));
        verts.Add(new(new( 3.5f, 4.5f, -2.2f), -Vector3.UnitZ, new(1, 0)));
        verts.Add(new(new(-3.5f, 4.5f, -2.2f), -Vector3.UnitZ, new(0, 0)));
        indices.AddRange([4u, 6u, 5u, 4u, 7u, 6u]);

        // Warm emissive bounce wall positioned off-axis in front of the stage receiver
        verts.Add(new(new(1.6f, -2.0f, -2.5f), -Vector3.UnitX, new(0, 1)));
        verts.Add(new(new(1.6f, -2.0f,  0.5f), -Vector3.UnitX, new(1, 1)));
        verts.Add(new(new(1.6f,  2.0f,  0.5f), -Vector3.UnitX, new(1, 0)));
        verts.Add(new(new(1.6f,  2.0f, -2.5f), -Vector3.UnitX, new(0, 0)));
        indices.AddRange([8u, 9u, 10u, 8u, 10u, 11u]);

        var mats = new[]
        {
            new SceneMaterial("StageReceiver", 0, 6, new(0.85f, 0.85f, 0.85f, 1f), Vector3.Zero, new(0.15f), 8f),
            new SceneMaterial("SunBlocker", 6, 6, new(0.25f, 0.25f, 0.28f, 1f), Vector3.Zero, Vector3.Zero, 4f),
            new SceneMaterial("WarmBounceWall", 12, 6, new(1.0f, 0.55f, 0.10f, 1f), Vector3.Zero, new(0.1f), 8f) { Emission = new(6.0f, 3.0f, 0.2f) },
        };
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.25f, 0.25f, 0.25f)),
            new OriginalStyleMaterialBinding(new(0.25f, 0.25f, 0.25f), DoubleSided: true),
            new OriginalStyleMaterialBinding(new(0.4f, 0.2f, 0.05f), DoubleSided: true),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(true, true, false) { UseSceneLighting = true, SemanticRole = MaterialSemanticRole.Stage },
            new OriginalFrameMaterialFlags(true, false, false) { UseSceneLighting = true, SemanticRole = MaterialSemanticRole.Stage },
            new OriginalFrameMaterialFlags(false, false, false) { UseSceneLighting = true, SemanticRole = MaterialSemanticRole.Stage },
        };

        var cam = new SceneCamera(new(0f, 0f, -6.5f), new(0f, 0f, 0f), Vector3.UnitY, 4f, 0.1f, 40f, VerticalFovDegrees: 42f, LeftHanded: true);
        var sunDir = Vector3.Normalize(new(0f, 0.65f, -0.76f));
        var snap = new SceneSnapshot(verts.ToArray(), indices.ToArray(), mats, [], Matrix4x4.Identity, cam, sunDir);
        var shadow = new OriginalSelfShadowOptions(ModernDirectionalShadowProjection.Fit(snap), 1024, 1024, true, false,
            OriginalTextureSampling.LinearClamp, OriginalDepthComparison.LessEqual)
        {
            FilterMode = ShadowFilterMode.PcfSoft,
            ShadowSoftness = 1.4f,
        };
        var v2Opts = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
            LightingFeedback: new ModernV2LightingFeedbackOptions(AmbientFloorConvergence: 1.0f, ChromaticAmbientTintStrength: 1.0f));
        var frame = new OriginalFrameScene(
            new OriginalStyleScene(snap, bindings, new OriginalStyleProfile(new(0.55f, 0.55f, 0.58f), new(0.5f), Matrix4x4.Identity)),
            null, null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, SelfShadow: shadow, PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = v2Opts },
            flags);

        var giOff = renderer.Render(frame, 128, 96);
        var giOn = renderer.Render(frame, 128, 96, new D3D12FrameRenderOptions
        {
            RayGiOptions = new RayGiOptions(LightingMode.SoftwareRayTracing, SamplesPerPixel: 8, Strength: 4.0f, Denoiser: RayGiDenoiser.Off),
        });

        Assert.Empty(renderer.LastDebugMessages);

        // Shadowed top-center stage pixel (64, 24) vs Sunlit bottom-center stage pixel (64, 72)
        int shadIdx = (24 * 128 + 64) * 4;
        int litIdx = (72 * 128 + 64) * 4;

        double lumaShadOff = 0.2126 * giOff.Rgba[shadIdx] + 0.7152 * giOff.Rgba[shadIdx + 1] + 0.0722 * giOff.Rgba[shadIdx + 2];
        double lumaShadOn = 0.2126 * giOn.Rgba[shadIdx] + 0.7152 * giOn.Rgba[shadIdx + 1] + 0.0722 * giOn.Rgba[shadIdx + 2];
        double lumaLitOn = 0.2126 * giOn.Rgba[litIdx] + 0.7152 * giOn.Rgba[litIdx + 1] + 0.0722 * giOn.Rgba[litIdx + 2];

        Assert.True(lumaShadOn > lumaShadOff + 1.5, $"Expected warm RayGI bounce to gently lift shadowed stage (off={lumaShadOff:F1}, on={lumaShadOn:F1}).");
        Assert.True(lumaLitOn - lumaShadOn > 25.0, $"Stage shadow contrast must stay crisp with Strength=4.0 RayGI (lit={lumaLitOn:F1}, shad={lumaShadOn:F1}).");
        Assert.True(giOn.Rgba[litIdx] <= 248 && giOn.Rgba[litIdx + 1] <= 248 && giOn.Rgba[litIdx + 2] <= 248,
            $"Sunlit stage must not blow out to clipped white (rgb=({giOn.Rgba[litIdx]},{giOn.Rgba[litIdx + 1]},{giOn.Rgba[litIdx + 2]})).");
    }

    [Fact]
    public void ModernV2NativeTaaWithRenderScaleBelowOneProducesValidDisplayOutput()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        var taaScaledOpts = scene.Options! with
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            Antialiasing = FrameAntialiasing.Taa,
            RenderScale = 0.75f,
            ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura),
        };
        var frame = new OriginalFrameScene(scene.Surface, scene.Outline, scene.OutlineOptions, taaScaledOpts, scene.Materials, scene.Lighting);

        using var renderer = new D3D12FrameRenderer();
        _ = renderer.Render(frame, 128, 96);
        var last = renderer.Render(frame, 128, 96);

        Assert.Equal(128, last.Width);
        Assert.Equal(96, last.Height);
        Assert.Contains(last.Rgba, static b => b != 0);
        Assert.True(renderer.ModernV2Statistics?.Active);
        Assert.Empty(renderer.LastDebugMessages);
    }

    [Fact]
    public void ModernV2ZeroEnvironmentStrengthDarkSceneConvergesNearDarkFloor()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        var darkProfile = scene.Surface.Profile with
        {
            LightAmbient = Vector3.Zero,
            LightSpecular = Vector3.Zero,
        };
        var brightAmbMats = scene.Surface.Snapshot.Materials
            .Select(m => m with { Ambient = new Vector3(0.95f, 0.95f, 0.95f) })
            .ToArray();
        var darkSnap = new SceneSnapshot(
            scene.Surface.Snapshot.Vertices, scene.Surface.Snapshot.Indices, brightAmbMats,
            scene.Surface.Snapshot.Textures, scene.Surface.Snapshot.World, scene.Surface.Snapshot.Camera,
            Vector3.Normalize(new Vector3(0f, 0.2f, 1f)));
        var zeroEnvLighting = new SceneLightingSnapshot([], settings: new SceneLightingSettings(EnvironmentStrength: 0.0f, ExposureEv: 0f));
        var darkScene = new OriginalFrameScene(
            new OriginalStyleScene(darkSnap, scene.Surface.Materials, darkProfile),
            scene.Outline, scene.OutlineOptions, scene.Options, scene.Materials, zeroEnvLighting);

        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        var legacyAmb = RenderOnce(runtime, cache, v2, darkScene, 128, 96,
            new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                LightingFeedback: new ModernV2LightingFeedbackOptions(AmbientFloorConvergence: 0.0f, DarkSceneAmbientFloor: 0.01f)));
        var converged = RenderOnce(runtime, cache, v2, darkScene, 128, 96,
            new ModernV2Options(ModernV2ToneMappingMode.GtUchimura,
                LightingFeedback: new ModernV2LightingFeedbackOptions(AmbientFloorConvergence: 1.0f, DarkSceneAmbientFloor: 0.01f)));

        Assert.True(AverageLuma(converged.Pixels) < AverageLuma(legacyAmb.Pixels) - 10.0);
        Assert.True(AverageLuma(converged.Pixels) < 28.0,
            $"Zero EnvironmentStrength dark scene should converge near dark floor instead of outdoor sky fill (luma={AverageLuma(converged.Pixels):F2}).");
        AssertZeroDebugErrors(runtime);
    }

    [Fact]
    public void ModernV2GpuSkinnedFaceBasisDoesNotTriggerCpuMaterialization()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        var snap = scene.Surface.Snapshot;
        var bindings = Enumerable.Repeat(
            new SceneSkinBinding(SceneSkinKind.Bdef1, 0, -1, -1, -1, new Vector4(1f, 0f, 0f, 0f)),
            snap.VertexCount).ToArray();
        var skinModel = new SceneSkinningModel(snap.Vertices, bindings, [], boneCount: 1);
        var deformation = new SceneDeformation(
            skinModel,
            [Matrix4x4.Identity],
            [],
            [],
            [],
            null,
            () => throw new InvalidOperationException("Modern V2 analyzer must not materialize GPU-skinned vertices on CPU."));
        var skinnedSnap = snap.WithDeferredDeformation(deformation);
        var skinnedFrame = new OriginalFrameScene(
            new OriginalStyleScene(skinnedSnap, scene.Surface.Materials, scene.Surface.Profile),
            scene.Outline,
            scene.OutlineOptions,
            scene.Options! with { PipelineMode = RenderPipelineMode.ModernV2 },
            scene.Materials,
            scene.Lighting);

        using var renderer = new D3D12FrameRenderer();
        var rendered = renderer.Render(skinnedFrame, 128, 96);

        Assert.False(deformation.IsMaterialized);
        Assert.Contains(rendered.Rgba, static b => b != 0);
        Assert.Empty(renderer.LastDebugMessages);
    }

    [Fact]
    public void ModernV2StraightAlphaOutlineWithSmaaPreservesCleanAlphaAndSilhouette()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        var noStageFlags = scene.Materials.ToArray();
        noStageFlags[0] = noStageFlags[0] with { SurfaceEnabled = false };
        var frame = new OriginalFrameScene(
            scene.Surface,
            scene.Outline,
            scene.OutlineOptions is { } outlineOpts ? outlineOpts with { ModelWidth = outlineOpts.ModelWidth * 1.5f } : null,
            scene.Options! with
            {
                PipelineMode = RenderPipelineMode.ModernV2,
                AlphaOutput = FrameAlphaOutput.Straight,
                BackgroundColor = Vector4.Zero,
                Antialiasing = FrameAntialiasing.Smaa1X,
                SmaaQuality = SmaaQuality.High,
                ModernV2 = new ModernV2Options(ModernV2ToneMappingMode.GtUchimura),
            },
            noStageFlags,
            scene.Lighting);

        using var renderer = new D3D12FrameRenderer();
        var rendered = renderer.Render(frame, 128, 96);

        Assert.Empty(renderer.LastDebugMessages);
        int bgIdx = (2 * 128 + 2) * 4;
        Assert.Equal(0, rendered.Rgba[bgIdx]);
        Assert.Equal(0, rendered.Rgba[bgIdx + 1]);
        Assert.Equal(0, rendered.Rgba[bgIdx + 2]);
        Assert.Equal(0, rendered.Rgba[bgIdx + 3]);

        int faceIdx = (62 * 128 + 64) * 4;
        Assert.Equal(255, rendered.Rgba[faceIdx + 3]);

        int veilIdx = (82 * 128 + 89) * 4;
        Assert.InRange(rendered.Rgba[veilIdx + 3], 80, 160);
        Assert.True(rendered.Rgba[veilIdx] + rendered.Rgba[veilIdx + 1] + rendered.Rgba[veilIdx + 2] > 0);
    }

    [Fact]
    public void ModernV2DarkRoomHairAndBodyProduceNoWhiteSpecularOrGlowFloor()
    {
        var scene = CreateAnimeCharacterAndStageTestScene();
        var darkProfile = scene.Surface.Profile with
        {
            LightAmbient = Vector3.Zero,
            LightSpecular = Vector3.Zero,
        };
        var darkMats = scene.Surface.Snapshot.Materials
            .Select(m => m with { Ambient = Vector3.Zero, Emission = Vector3.Zero })
            .ToArray();
        var darkSnap = new SceneSnapshot(
            scene.Surface.Snapshot.Vertices, scene.Surface.Snapshot.Indices, darkMats,
            scene.Surface.Snapshot.Textures, scene.Surface.Snapshot.World, scene.Surface.Snapshot.Camera,
            Vector3.Normalize(new Vector3(0.4f, 0.7f, -0.8f)));
        var zeroEnvLighting = new SceneLightingSnapshot([], settings: new SceneLightingSettings(EnvironmentStrength: 0.0f, ExposureEv: 0f));
        var noStageFlags = scene.Materials.ToArray();
        noStageFlags[0] = noStageFlags[0] with { SurfaceEnabled = false };
        var darkScene = new OriginalFrameScene(
            new OriginalStyleScene(darkSnap, scene.Surface.Materials, darkProfile),
            scene.Outline,
            scene.OutlineOptions,
            scene.Options! with
            {
                PipelineMode = RenderPipelineMode.ModernV2,
                BackgroundColor = Vector4.Zero,
                ModernV2 = new ModernV2Options(
                    ModernV2ToneMappingMode.GtUchimura,
                    LightingFeedback: new ModernV2LightingFeedbackOptions(
                        AmbientFloorConvergence: 1.0f,
                        DarkSceneAmbientFloor: 0.0f,
                        HairAnisotropicSpecularStrength: 1.0f)),
            },
            noStageFlags,
            zeroEnvLighting);

        using var renderer = new D3D12FrameRenderer();
        var rendered = renderer.Render(darkScene, 128, 96);

        Assert.Empty(renderer.LastDebugMessages);
        int maxChannel = 0;
        for (int i = 0; i < rendered.Rgba.Length; i += 4)
        {
            maxChannel = Math.Max(maxChannel, Math.Max(rendered.Rgba[i], Math.Max(rendered.Rgba[i + 1], rendered.Rgba[i + 2])));
        }
        Assert.True(maxChannel <= 16, $"Dark room with zero primary light & zero ambient must not show white hair specular or 0.25 glow floor (maxChannel={maxChannel}).");
    }

    private sealed class DelegateV2PluginProvider(Func<int, MaterialSemanticRole, ModernV2PluginMaterialDrawData?> resolver)
        : IModernV2PluginStyleProvider
    {
        public ModernV2PluginMaterialDrawData? ResolveMaterial(int materialIndex, MaterialSemanticRole defaultRole)
            => resolver(materialIndex, defaultRole);
    }

    private static (byte[] Pixels, ModernV2FrameStatistics Stats) RenderOnce(
        D3D12GpuRuntime runtime,
        D3D12GpuCache cache,
        ModernV2Renderer v2,
        OriginalFrameScene baseScene,
        int width,
        int height,
        ModernV2Options v2Options,
        D3D12BloomOptions? bloom = null,
        ScreenSpaceAoOptions? ssao = null)
    {
        var opts = (baseScene.Options ?? new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)) with
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            ModernV2 = v2Options,
            ScreenSpaceAo = ssao,
        };
        var frame = new OriginalFrameScene(baseScene.Surface, baseScene.Outline, baseScene.OutlineOptions, opts, baseScene.Materials, baseScene.Lighting);

        var ctx = runtime.Begin();
        try
        {
            var disp = CreateReadbackTarget(runtime, ctx, width, height);
            var vb = cache.Buffer(MemoryMarshal.AsBytes(frame.Surface.Snapshot.Vertices), ResourceStates.VertexAndConstantBuffer);
            var ib = cache.Buffer(MemoryMarshal.AsBytes(frame.Surface.Snapshot.Indices), ResourceStates.IndexBuffer);
            var res = v2.Record(ctx, frame, disp, width, height, vb, ib, bloomOptions: bloom);
            byte[] pixels = ReadbackPixels(runtime, ctx, disp);
            v2.CommitFrame();
            return (pixels, res.Statistics);
        }
        finally
        {
            runtime.Abort();
        }
    }

    private static D3D12GpuTarget CreateReadbackTarget(D3D12GpuRuntime runtime, D3D12RecordingContext ctx, int width, int height)
    {
        var res = runtime.Transients.Resource(ctx, HeapType.Default,
            ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm, (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.RenderTarget);
        var rtv = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 1));
        ctx.Device.CreateRenderTargetView(res, null, rtv.GetCPUDescriptorHandleForHeapStart());
        return runtime.Transients.Track(new D3D12GpuTarget("$v2-test-out", res, rtv.GetCPUDescriptorHandleForHeapStart(), width, height, Format.R8G8B8A8_UNorm, false));
    }

    private static byte[] ReadbackPixels(D3D12GpuRuntime runtime, D3D12RecordingContext ctx, D3D12GpuTarget target)
    {
        ctx.Commands.UnsetRenderTargets();
        ctx.Transition(target, ResourceStates.CopySource);
        var footprints = new PlacedSubresourceFootPrint[1];
        var rows = new int[1];
        var rowSizes = new ulong[1];
        ctx.Device.GetCopyableFootprints(target.Resource.Description, 0, 1, 0, footprints, rows, rowSizes, out ulong totalBytes);
        var readback = runtime.Transients.Resource(ctx, HeapType.Readback, ResourceDescription.Buffer(totalBytes), ResourceStates.CopyDest);
        ctx.Commands.CopyTextureRegion(new TextureCopyLocation(readback, footprints[0]), 0, 0, 0, new TextureCopyLocation(target.Resource, 0));
        ulong fence = runtime.Submit();
        runtime.Wait(fence);
        var pixels = new byte[checked(target.Width * target.Height * 4)];
        var mapped = readback.Map<byte>(0, checked((int)totalBytes));
        try
        {
            for (int y = 0; y < target.Height; y++)
                mapped.Slice(y * footprints[0].Footprint.RowPitch, target.Width * 4).CopyTo(pixels.AsSpan(y * target.Width * 4, target.Width * 4));
        }
        finally { readback.Unmap(0); }
        return pixels;
    }

    private static double AverageLuma(byte[] rgba)
    {
        double sum = 0;
        int count = rgba.Length / 4;
        for (int i = 0; i < rgba.Length; i += 4)
            sum += 0.2126 * rgba[i] + 0.7152 * rgba[i + 1] + 0.0722 * rgba[i + 2];
        return sum / Math.Max(count, 1);
    }

    private static void AssertZeroDebugErrors(D3D12GpuRuntime runtime)
    {
        if (runtime.DebugQueue is null) return;
        var msgs = new List<string>();
        for (ulong i = 0; i < runtime.DebugQueue.NumStoredMessages; i++)
            msgs.Add(runtime.DebugQueue.GetMessage(i).ToString());
        Assert.Empty(msgs);
    }

    private static OriginalFrameScene CreateAnimeCharacterAndStageTestScene()
    {
        // Build a synthetic scene containing Face, Eye, Hair (bangs in front of eye/face), Body, Translucent veil, and Stage floor.
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        void AddQuad(Vector3 center, float halfW, float halfH, Vector3 normal)
        {
            uint baseIdx = (uint)verts.Count;
            verts.Add(new(center + new Vector3(-halfW, -halfH, 0), normal, new(0, 1)));
            verts.Add(new(center + new Vector3( halfW, -halfH, 0), normal, new(1, 1)));
            verts.Add(new(center + new Vector3( halfW,  halfH, 0), normal, new(1, 0)));
            verts.Add(new(center + new Vector3(-halfW,  halfH, 0), normal, new(0, 0)));
            indices.AddRange([baseIdx, baseIdx + 2, baseIdx + 1, baseIdx, baseIdx + 3, baseIdx + 2]);
        }

        // 0: Stage floor/wall behind character
        AddQuad(new(0, 0, 4f), 8f, 6f, -Vector3.UnitZ);
        // 1: Face
        AddQuad(new(0, 0.5f, 0f), 1.4f, 1.4f, -Vector3.UnitZ);
        // 2: Eye (just in front of face)
        AddQuad(new(-0.4f, 0.7f, -0.05f), 0.35f, 0.25f, -Vector3.UnitZ);
        // 3: Hair bangs (in front of upper face and overlapping Eye!)
        AddQuad(new(-0.2f, 1.0f, -0.35f), 1.5f, 0.7f, -Vector3.UnitZ);
        // 4: Translucent ribbon
        AddQuad(new(1.1f, -0.5f, -0.2f), 0.6f, 0.9f, -Vector3.UnitZ);
        // 5: Eyebrow behind FrontHair bangs (verifies eyebrow-only over-hair stencil without opaque eye sclera bleed)
        AddQuad(new(-0.4f, 1.25f, -0.05f), 0.45f, 0.14f, -Vector3.UnitZ);

        var texPixels = new byte[4 * 4 * 4];
        for (int i = 0; i < texPixels.Length; i += 4)
        {
            texPixels[i] = 235; texPixels[i + 1] = 215; texPixels[i + 2] = 200; texPixels[i + 3] = 255;
        }
        var tex = new SceneTexture("diffuse-test", 4, 4, texPixels);

        var materials = new[]
        {
            new SceneMaterial("StageWall", 0, 6, new(0.55f, 0.60f, 0.72f, 1f), Vector3.Zero, new(0.2f), 8f, DiffuseTexture: 0),
            new SceneMaterial("Face", 6, 6, new(1.0f, 0.92f, 0.86f, 1f), Vector3.Zero, new(0.45f), 8f, DiffuseTexture: 0),
            new SceneMaterial("Eye_L", 12, 6, new(0.25f, 0.55f, 0.95f, 1f), new(0.6f), new(0.4f), 32f, DiffuseTexture: 0),
            new SceneMaterial("FrontHair", 18, 6, new(0.90f, 0.45f, 0.65f, 1f), new(0.5f), new(0.35f), 24f, DiffuseTexture: 0),
            new SceneMaterial("SheerVeil", 24, 6, new(0.85f, 0.92f, 1.0f, 0.45f), Vector3.Zero, new(0.2f), 8f, DiffuseTexture: 0, AlphaCutoff: 0f),
            new SceneMaterial("Eyebrow_L", 30, 6, new(0.15f, 0.85f, 0.90f, 1f), new(0.4f), new(0.3f), 16f, DiffuseTexture: 0),
        };
        var bindings = Enumerable.Repeat(new OriginalStyleMaterialBinding(new(0.68f, 0.58f, 0.65f)), materials.Length).ToArray();
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(true, true, false) { UseSceneLighting = true, SemanticRole = MaterialSemanticRole.Stage },
            new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Face },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eye },
            new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Hair },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow },
        };

        var camera = new SceneCamera(new(0, 0.4f, -7f), new(0, 0.4f, 0f), Vector3.UnitY, 6f, 0.1f, 60f, VerticalFovDegrees: 35f, LeftHanded: true);
        var snapshot = new SceneSnapshot(verts.ToArray(), indices.ToArray(), materials, [tex], Matrix4x4.Identity, camera, Vector3.Normalize(new(0.4f, 0.7f, -0.8f)));
        var outlineVerts = verts.Select((v, idx) => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, Math.Min(idx / 4, materials.Length - 1))).ToArray();
        var outlineMats = materials.Select((_, i) => new OriginalOutlineMaterial(i == 0 ? 0f : 1.0f, new(0.15f, 0.1f, 0.12f, 1f), DrawEnabled: i != 0)).ToArray();
        var outline = new OriginalOutlineData(outlineVerts, outlineMats);
        var outlineOpts = new OriginalOutlineOptions(new(0, 0.4f, 0, 1), Matrix4x4.Identity, camera.Eye, 35f, 1.0f, Eligible: true);

        return new OriginalFrameScene(
            new OriginalStyleScene(snapshot, bindings),
            outline,
            outlineOpts,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2),
            flags);
    }

    [Fact]
    public void ModernV2MotionVectorsTrackDeformedVerticesWithStationaryCamera()
    {
        const int Width = 128;
        const int Height = 96;
        var camera = new SceneCamera(
            new(0f, 0f, -5f), new(0f, 0f, 0f), Vector3.UnitY,
            6f, 0.1f, 60f, VerticalFovDegrees: 45f, LeftHanded: true);
        var tex = new SceneTexture("vel-diffuse", 4, 4,
        [
            220, 220, 220, 255, 220, 220, 220, 255, 220, 220, 220, 255, 220, 220, 220, 255,
            220, 220, 220, 255, 220, 220, 220, 255, 220, 220, 220, 255, 220, 220, 220, 255,
            220, 220, 220, 255, 220, 220, 220, 255, 220, 220, 220, 255, 220, 220, 220, 255,
            220, 220, 220, 255, 220, 220, 220, 255, 220, 220, 220, 255, 220, 220, 220, 255,
        ]);

        OriginalFrameScene BuildFrameScene(Vector3 offset, bool addExtraTriangle = false)
        {
            var verts = new List<SceneVertex>
            {
                new(offset + new Vector3(-1f, -1f, 0f), -Vector3.UnitZ, new(0f, 1f)),
                new(offset + new Vector3( 1f, -1f, 0f), -Vector3.UnitZ, new(1f, 1f)),
                new(offset + new Vector3( 1f,  1f, 0f), -Vector3.UnitZ, new(1f, 0f)),
                new(offset + new Vector3(-1f,  1f, 0f), -Vector3.UnitZ, new(0f, 0f)),
            };
            var indices = new List<uint> { 0, 2, 1, 0, 3, 2 };
            if (addExtraTriangle)
            {
                verts.Add(new(new Vector3(-3f, -2f, 1f), -Vector3.UnitZ, new(0f, 1f)));
                verts.Add(new(new Vector3(-2f, -2f, 1f), -Vector3.UnitZ, new(1f, 1f)));
                verts.Add(new(new Vector3(-2.5f, -1f, 1f), -Vector3.UnitZ, new(0.5f, 0f)));
                indices.AddRange([4u, 6u, 5u]);
            }
            var mat = new SceneMaterial("Body", 0, indices.Count, new(0.8f, 0.8f, 0.9f, 1f), Vector3.Zero, new(0.2f), 8f, DiffuseTexture: 0);
            var snapshot = new SceneSnapshot(
                verts.ToArray(), indices.ToArray(), [mat], [tex],
                Matrix4x4.Identity, camera, Vector3.Normalize(new(0.2f, 0.6f, -0.8f)));
            var flags = new[] { new OriginalFrameMaterialFlags(true, true, false) { SemanticRole = MaterialSemanticRole.Face } };
            return new OriginalFrameScene(
                new OriginalStyleScene(snapshot, [new OriginalStyleMaterialBinding(new(0.6f, 0.6f, 0.7f))]),
                null,
                null,
                new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2),
                flags);
        }

        static Vector2 ProjectPixel(SceneCamera cam, Vector3 worldPos)
        {
            var clip = Vector4.Transform(new Vector4(worldPos, 1f), cam.ViewProjection(Width, Height));
            var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
            var uv = new Vector2(0.5f + 0.5f * ndc.X, 0.5f - 0.5f * ndc.Y);
            return new Vector2(uv.X * Width, uv.Y * Height);
        }

        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        Vector2 CaptureCenterVelocity(Vector3 offset, bool resetHistory, bool addExtraTriangle = false)
        {
            var scene = BuildFrameScene(offset, addExtraTriangle);
            var ctx = runtime.Begin();
            try
            {
                var disp = CreateReadbackTarget(runtime, ctx, Width, Height);
                var vb = cache.Buffer(MemoryMarshal.AsBytes(scene.Surface.Snapshot.Vertices), ResourceStates.VertexAndConstantBuffer);
                var ib = cache.Buffer(MemoryMarshal.AsBytes(scene.Surface.Snapshot.Indices), ResourceStates.IndexBuffer);

                ID3D12Resource? velReadback = null;
                var footprints = new PlacedSubresourceFootPrint[1];
                ulong totalBytes = 0;

                v2.Record(ctx, scene, disp, Width, Height, vb, ib,
                    resetVelocityHistory: resetHistory,
                    hdrUpscaleOrTaa: (hdr, inputs) =>
                    {
                        var rows = new int[1];
                        var rowSizes = new ulong[1];
                        ctx.Device.GetCopyableFootprints(inputs.MotionVectors.Description, 0, 1, 0, footprints, rows, rowSizes, out totalBytes);
                        velReadback = runtime.Transients.Resource(ctx, HeapType.Readback, ResourceDescription.Buffer(totalBytes), ResourceStates.CopyDest);
                        ctx.Commands.ResourceBarrierTransition(inputs.MotionVectors, D3D12TemporalInputs.ShaderReadState, ResourceStates.CopySource);
                        ctx.Commands.CopyTextureRegion(new TextureCopyLocation(velReadback, footprints[0]), 0, 0, 0, new TextureCopyLocation(inputs.MotionVectors, 0));
                        ctx.Commands.ResourceBarrierTransition(inputs.MotionVectors, ResourceStates.CopySource, D3D12TemporalInputs.ShaderReadState);
                        return hdr;
                    });

                ulong fence = runtime.Submit();
                v2.CommitFrame();
                runtime.Wait(fence);

                Assert.NotNull(velReadback);
                Vector2 pxPos = ProjectPixel(camera, offset);
                int px = Math.Clamp((int)MathF.Floor(pxPos.X), 0, Width - 1);
                int py = Math.Clamp((int)MathF.Floor(pxPos.Y), 0, Height - 1);

                var mapped = velReadback!.Map<byte>(0, checked((int)totalBytes));
                try
                {
                    int byteOffset = py * footprints[0].Footprint.RowPitch + px * 8;
                    return MemoryMarshal.Read<Vector2>(mapped.Slice(byteOffset, 8));
                }
                finally { velReadback.Unmap(0); }
            }
            finally { runtime.Abort(); }
        }

        var prevOffset = Vector3.Zero;
        var currOffset = new Vector3(0.5f, 0f, 0f);
        Vector2 v0 = CaptureCenterVelocity(prevOffset, resetHistory: true);
        Assert.InRange(MathF.Abs(v0.X), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(v0.Y), 0f, 1e-3f);

        Vector2 v1 = CaptureCenterVelocity(currOffset, resetHistory: false);
        Vector2 expectedV1 = ProjectPixel(camera, prevOffset) - ProjectPixel(camera, currOffset);
        Assert.True(MathF.Abs(expectedV1.X) > 5f);
        Assert.InRange(v1.X, expectedV1.X - 0.5f, expectedV1.X + 0.5f);
        Assert.InRange(v1.Y, -0.25f, 0.25f);

        Vector2 v2Reset = CaptureCenterVelocity(new Vector3(0.9f, 0f, 0f), resetHistory: true);
        Assert.InRange(MathF.Abs(v2Reset.X), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(v2Reset.Y), 0f, 1e-3f);

        Vector2 v3TopoChange = CaptureCenterVelocity(new Vector3(1.3f, 0f, 0f), resetHistory: false, addExtraTriangle: true);
        Assert.InRange(MathF.Abs(v3TopoChange.X), 0f, 1e-3f);
        Assert.InRange(MathF.Abs(v3TopoChange.Y), 0f, 1e-3f);

        AssertZeroDebugErrors(runtime);

        // Also exercise end-to-end TAA + dynamic vertex shift through D3D12FrameRenderer.
        using var frameRenderer = new D3D12FrameRenderer();
        for (int f = 0; f < 2; f++)
        {
            var baseFrame = BuildFrameScene(f == 0 ? Vector3.Zero : new Vector3(0.4f, 0f, 0f));
            var taaOpts = baseFrame.Options! with { Antialiasing = FrameAntialiasing.Taa };
            var taaFrame = new OriginalFrameScene(baseFrame.Surface, baseFrame.Outline, baseFrame.OutlineOptions, taaOpts, baseFrame.Materials);
            var rendered = frameRenderer.Render(taaFrame, Width, Height);
            Assert.Contains(rendered.Rgba, static b => b != 0);
            Assert.True(frameRenderer.ModernV2Statistics!.Active);
            Assert.Empty(frameRenderer.LastDebugMessages);
        }
    }

    [Fact]
    public void ModernV2SequentialGraphsAndSsaaReuseTransientHeapsWithoutGrowth()
    {
        using var runtime = new D3D12GpuRuntime();
        using var graph = new ModernV2RenderGraph(runtime);

        var ctx = runtime.Begin();
        try
        {
            const int SeqCount = 8;
            for (int i = 0; i < SeqCount; i++)
            {
                var exported = CreateReadbackTarget(runtime, ctx, 64, 64);
                graph.BeginGraph();
                var tmp = graph.CreateTransientTexture(new RgTextureDesc(
                    $"SeqTmp.{i}", 64, 64, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
                var rgExp = graph.ImportTexture(
                    exported.Name, exported.Resource, exported.State, ResourceStates.RenderTarget,
                    64, 64, exported.Format, rtv: exported.Handle);
                graph.AddPass("FillTmp",
                    b => b.Write(tmp, RgResourceUsage.RenderTarget),
                    c => c.Commands.ClearRenderTargetView(c.GetRtv(tmp), new Vortice.Mathematics.Color4(0.15f, 0.25f, 0.35f, 1f)));
                graph.AddPass("WriteOut",
                    b =>
                    {
                        b.Read(tmp, RgResourceUsage.PixelShaderRead);
                        b.Write(rgExp, RgResourceUsage.RenderTarget);
                    },
                    c => c.Commands.ClearRenderTargetView(c.GetRtv(rgExp), new Vortice.Mathematics.Color4(0.25f, 0.35f, 0.45f, 1f)));

                var stats = graph.Execute(ctx);
                exported.State = ResourceStates.RenderTarget;
                if (i > 0)
                {
                    Assert.True(stats.AliasingBarrierCount > 0,
                        $"Sequential graph {i} reusing the same-frame heap must emit aliasing barriers.");
                }
            }

            ulong fence = runtime.Submit();
            runtime.Wait(fence);
        }
        finally
        {
            runtime.Abort();
        }

        Assert.NotNull(graph.HeapPool);
        Assert.True(graph.HeapPool!.LiveHeapCount <= 1,
            $"Expected sequential graphs in the same frame to reuse 1 pooled heap instead of retaining {graph.HeapPool.LiveHeapCount}.");
        Assert.True(graph.HeapPool.HeapReuses >= 7,
            $"Expected >=7 sequential heap reuses within one recording slot, got {graph.HeapPool.HeapReuses}.");
        AssertZeroDebugErrors(runtime);

        // Exercise 4x spatial supersampling end-to-end in Modern V2 and verify zero debug validation errors.
        var ssaaScene = CreateAnimeCharacterAndStageTestScene();
        var ssaaOpts = ssaaScene.Options! with
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            SpatialSamples = 4,
            Antialiasing = FrameAntialiasing.Off,
        };
        var ssaaFrame = new OriginalFrameScene(
            ssaaScene.Surface, ssaaScene.Outline, ssaaScene.OutlineOptions, ssaaOpts, ssaaScene.Materials, ssaaScene.Lighting);
        using var frameRenderer = new D3D12FrameRenderer();
        var rendered = frameRenderer.Render(ssaaFrame, 96, 72);
        Assert.Contains(rendered.Rgba, static b => b != 0);
        Assert.True(frameRenderer.ModernV2Statistics!.Active);
        Assert.Empty(frameRenderer.LastDebugMessages);
    }

    [Fact]
    public void ModernV2NativeLightCastShadowsOccludesReceiverBehindBlocker()
    {
        const int Width = 128;
        const int Height = 96;
        var camera = new SceneCamera(
            new(0f, 0f, -6f), new(0f, 0f, 0f), Vector3.UnitY,
            6f, 0.1f, 60f, VerticalFovDegrees: 45f, LeftHanded: true);

        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        void AddQuad(Vector3 center, float halfW, float halfH)
        {
            uint baseIdx = (uint)verts.Count;
            verts.Add(new(center + new Vector3(-halfW, -halfH, 0f), -Vector3.UnitZ, new(0f, 1f)));
            verts.Add(new(center + new Vector3( halfW, -halfH, 0f), -Vector3.UnitZ, new(1f, 1f)));
            verts.Add(new(center + new Vector3( halfW,  halfH, 0f), -Vector3.UnitZ, new(1f, 0f)));
            verts.Add(new(center + new Vector3(-halfW,  halfH, 0f), -Vector3.UnitZ, new(0f, 0f)));
            indices.AddRange([baseIdx, baseIdx + 2, baseIdx + 1, baseIdx, baseIdx + 3, baseIdx + 2]);
        }

        // Material 0: Large receiver wall at z = +2f.
        // Material 1: Narrow blocker wall at z = 0f casting shadow from off-axis light onto receiver x = +2.0f.
        AddQuad(new(0f, 0f, 2f), 5.0f, 3.5f);
        AddQuad(new(0f, 0f, 0f), 0.5f, 1.4f);

        var whiteTex = new SceneTexture("white-diffuse", 2, 2,
        [
            255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255,
        ]);
        var materials = new[]
        {
            new SceneMaterial("ReceiverWall", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("BlockerWall", 6, 6, new(0.2f, 0.2f, 0.2f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
        };
        var snapshot = new SceneSnapshot(
            verts.ToArray(), indices.ToArray(), materials, [whiteTex],
            Matrix4x4.Identity, camera, Vector3.Normalize(new(0f, 1f, -1f)));

        var stageId = Guid.NewGuid();
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(Vector3.One),
            new OriginalStyleMaterialBinding(Vector3.One),
        };
        var darkProfile = new OriginalStyleProfile(Vector3.Zero, Vector3.Zero, Matrix4x4.Identity);
        var style = new OriginalStyleScene(snapshot, bindings, darkProfile);
        var matFlags = new[]
        {
            new OriginalFrameMaterialFlags(CastSelfShadow: false, ReceiveSelfShadow: true, CastGroundShadow: false)
            {
                UseSceneLighting = true,
                SemanticRole = MaterialSemanticRole.Stage,
                LightReceiverObjectId = stageId,
            },
            new OriginalFrameMaterialFlags(CastSelfShadow: true, ReceiveSelfShadow: false, CastGroundShadow: false)
            {
                UseSceneLighting = true,
                SemanticRole = MaterialSemanticRole.Stage,
                LightReceiverObjectId = stageId,
            },
        };
        var v2Opts = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            LightingFeedback: new ModernV2LightingFeedbackOptions(DarkSceneAmbientFloor: 0f));
        var frameOpts = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal, false, false,
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = v2Opts,
        };

        var lightPos = new Vector3(-2.0f, 0f, -3.0f);
        var spotDir = Vector3.Normalize(Vector3.Zero - lightPos);
        var spotRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(-spotDir.X, -spotDir.Z));

        (byte[] Pixels, D3D12FrameRenderer Renderer) RenderWithLight(SceneLightKind kind, bool castShadows)
        {
            var light = new NativeSceneLight(
                Guid.NewGuid(),
                $"OffAxis{kind}",
                kind,
                lightPos,
                kind == SceneLightKind.Spot ? spotRot : Quaternion.Identity,
                Vector3.One,
                Intensity: 8.0f,
                Range: 25f,
                InnerConeRadians: 0.6f,
                OuterConeRadians: 1.0f,
                CastShadows: castShadows,
                Receivers: new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [stageId]));
            var lighting = new SceneLightingSnapshot([light], null, new SceneLightingSettings(EnvironmentStrength: 0f));
            var frame = new OriginalFrameScene(style, null, null, frameOpts, matFlags, lighting);
            var renderer = new D3D12FrameRenderer();
            var output = renderer.Render(frame, Width, Height);
            Assert.True(renderer.ModernV2Statistics!.Active);
            Assert.Empty(renderer.LastDebugMessages);
            return (output.Rgba, renderer);
        }

        double SampleRegionLuma(byte[] rgba, Vector3 worldPos)
        {
            var clip = Vector4.Transform(new Vector4(worldPos, 1f), camera.ViewProjection(Width, Height));
            var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
            var uv = new Vector2(0.5f + 0.5f * ndc.X, 0.5f - 0.5f * ndc.Y);
            int cx = Math.Clamp((int)MathF.Floor(uv.X * Width), 2, Width - 3);
            int cy = Math.Clamp((int)MathF.Floor(uv.Y * Height), 2, Height - 3);
            double sum = 0;
            int count = 0;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int idx = ((cy + dy) * Width + (cx + dx)) * 4;
                    sum += 0.2126 * rgba[idx] + 0.7152 * rgba[idx + 1] + 0.0722 * rgba[idx + 2];
                    count++;
                }
            }
            return sum / count;
        }

        foreach (var kind in new[] { SceneLightKind.Point, SceneLightKind.Spot })
        {
            var (unshadowedPixels, rUnshadowed) = RenderWithLight(kind, castShadows: false);
            var (shadowedPixels, rShadowed) = RenderWithLight(kind, castShadows: true);
            using (rUnshadowed)
            using (rShadowed)
            {
                var occludedPoint = new Vector3(1.35f, 0f, 2.0f);
                var litPoint = new Vector3(-1.8f, 0f, 2.0f);

                double occludedOffLuma = SampleRegionLuma(unshadowedPixels, occludedPoint);
                double occludedOnLuma = SampleRegionLuma(shadowedPixels, occludedPoint);
                double litOffLuma = SampleRegionLuma(unshadowedPixels, litPoint);
                double litOnLuma = SampleRegionLuma(shadowedPixels, litPoint);

                Assert.True(occludedOffLuma > 30.0, $"[{kind}] Expected unshadowed receiver pixel to be lit, got luma={occludedOffLuma:F2}.");
                Assert.True(occludedOnLuma < occludedOffLuma * 0.35,
                    $"[{kind}] Expected blocker shadow to strongly occlude receiver pixel (shadowed={occludedOnLuma:F2}, unshadowed={occludedOffLuma:F2}).");
                Assert.True(litOnLuma >= litOffLuma * 0.90,
                    $"[{kind}] Expected unoccluded receiver pixel to remain lit (shadowedRun={litOnLuma:F2}, unshadowedRun={litOffLuma:F2}).");
            }
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2TextureAlphaTranslucentRoutesWithoutDepthWriteAndShowsBackGeometry()
    {
        const int Width = 128;
        const int Height = 96;
        var camera = new SceneCamera(
            new(0f, 0f, -5f), new(0f, 0f, 0f), Vector3.UnitY,
            6f, 0.1f, 60f, VerticalFovDegrees: 45f, LeftHanded: true);

        byte[] solidTex(byte r, byte g, byte b, byte a) =>
        [
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
        ];
        byte[] binaryCutoutPixels =
        [
            255, 255, 255, 255, 255, 255, 255, 0,   255, 255, 255, 255, 255, 255, 255, 0,
            255, 255, 255, 0,   255, 255, 255, 255, 255, 255, 255, 0,   255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 0,   255, 255, 255, 255, 255, 255, 255, 0,
            255, 255, 255, 0,   255, 255, 255, 255, 255, 255, 255, 0,   255, 255, 255, 255,
        ];

        var textures = new[]
        {
            new SceneTexture("partial-alpha-veil", 4, 4, solidTex(255, 40, 40, 128)),
            new SceneTexture("opaque-green-wall", 4, 4, solidTex(40, 255, 40, 255)),
            new SceneTexture("binary-cutout", 4, 4, binaryCutoutPixels),
            new SceneTexture("partial-alpha-brow", 4, 4, solidTex(255, 240, 40, 140)),
        };

        var verts = new SceneVertex[]
        {
            // Material 0: Front red quad (Diffuse.W = 1.0, AlphaCutoff = 0, partial-alpha texture)
            new(new(-1.2f, -1.2f, -0.5f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 1.2f, -1.2f, -0.5f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 1.2f,  1.2f, -0.5f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.2f,  1.2f, -0.5f), -Vector3.UnitZ, new(0f, 0f)),
            // Material 1: Back green opaque quad drawn AFTER Material 0
            new(new(-1.8f, -1.8f, 0.5f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 1.8f, -1.8f, 0.5f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 1.8f,  1.8f, 0.5f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.8f,  1.8f, 0.5f), -Vector3.UnitZ, new(0f, 0f)),
            // Material 2: Binary alpha-test cutout triangle (Diffuse.W = 1.0, AlphaCutoff = 0.5) far off-center
            new(new(-3.2f, -2.0f, 1.0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(-2.4f, -2.0f, 1.0f), -Vector3.UnitZ, new(1f, 1f)),
            new(new(-2.8f, -1.2f, 1.0f), -Vector3.UnitZ, new(0.5f, 0f)),
        };
        uint[] indices =
        [
            0, 2, 1, 0, 3, 2,
            4, 6, 5, 4, 7, 6,
            8, 10, 9,
        ];
        var materials = new[]
        {
            new SceneMaterial("FrontVeilTex", 0, 6, new(0.95f, 0.15f, 0.15f, 1.0f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0, AlphaCutoff: 0f),
            new SceneMaterial("BackGreenWall", 6, 6, new(0.15f, 0.95f, 0.15f, 1.0f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 1, AlphaCutoff: 0f),
            new SceneMaterial("BinaryCutout", 12, 3, new(1f, 1f, 1f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 2, AlphaCutoff: 0.5f),
        };
        var snapshot = new SceneSnapshot(
            verts, indices, materials, textures,
            Matrix4x4.Identity, camera, Vector3.Normalize(new(0f, 0.3f, -1f)));
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.85f, 0.15f, 0.15f)),
            new OriginalStyleMaterialBinding(new(0.15f, 0.85f, 0.15f)),
            new OriginalStyleMaterialBinding(new(0.8f, 0.8f, 0.8f)),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Stage },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth },
        };
        var frameOpts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(
                ModernV2ToneMappingMode.GtUchimura,
                Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: false)),
        };
        var frame = new OriginalFrameScene(new OriginalStyleScene(snapshot, bindings), null, null, frameOpts, flags);

        // Translucent parity check: partial-alpha texture with Diffuse.W == 1 must classify as translucent, while binary cutout must not.
        Assert.True(OriginalStyleHelpers.IsTranslucentMaterial(frame, 0));
        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(frame, 1));
        Assert.False(OriginalStyleHelpers.IsTranslucentMaterial(frame, 2));

        using var renderer = new D3D12FrameRenderer();
        var rendered = renderer.Render(frame, Width, Height);
        Assert.True(renderer.ModernV2Statistics!.Active);
        Assert.Empty(renderer.LastDebugMessages);

        int centerIdx = ((Height / 2) * Width + (Width / 2)) * 4;
        byte r = rendered.Rgba[centerIdx];
        byte g = rendered.Rgba[centerIdx + 1];
        // Front partial-alpha quad must not write depth or occlude the back green quad drawn after it.
        Assert.True(r >= 50 && g >= 50,
            $"Expected front partial-alpha quad to route to translucent pass without writing depth so back green quad blends through, got RGB=({r},{g},{rendered.Rgba[centerIdx + 2]}).");

        // Also verify partial-alpha Eyebrow still participates in V2.StencilEyeOverHair behind opaque Hair bangs.
        var browVerts = new SceneVertex[]
        {
            // Material 0: Opaque blue Hair bangs in front (z = -0.3)
            new(new(-1.5f, -1.5f, -0.3f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 1.5f, -1.5f, -0.3f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 1.5f,  1.5f, -0.3f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.5f,  1.5f, -0.3f), -Vector3.UnitZ, new(0f, 0f)),
            // Material 1: Partial-alpha Eyebrow behind hair (z = 0.2, Diffuse.W = 1.0, partial-alpha texture)
            new(new(-0.8f, -0.8f, 0.2f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 0.8f, -0.8f, 0.2f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 0.8f,  0.8f, 0.2f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-0.8f,  0.8f, 0.2f), -Vector3.UnitZ, new(0f, 0f)),
        };
        uint[] browIndices = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6];
        var browMats = new[]
        {
            new SceneMaterial("HairBangs", 0, 6, new(0.15f, 0.25f, 0.90f, 1.0f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 1),
            new SceneMaterial("BrowAlphaTex", 6, 6, new(0.95f, 0.90f, 0.15f, 1.0f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 3, AlphaCutoff: 0f),
        };
        var browSnap = new SceneSnapshot(
            browVerts, browIndices, browMats, textures,
            Matrix4x4.Identity, camera, Vector3.Normalize(new(0f, 0.3f, -1f)));
        var browFrame = new OriginalFrameScene(
            new OriginalStyleScene(browSnap, [new(new(0.15f, 0.25f, 0.85f)), new(new(0.95f, 0.90f, 0.15f))]),
            null,
            null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(
                    ModernV2ToneMappingMode.GtUchimura,
                    Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: true, EyeOverHairOpacity: 0.7f)),
            },
            [
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair },
                new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow },
            ]);
        var browRendered = renderer.Render(browFrame, Width, Height);
        Assert.Empty(renderer.LastDebugMessages);
        int browCenterR = browRendered.Rgba[centerIdx];
        Assert.True(browCenterR >= 40,
            $"Expected partial-alpha eyebrow to remain in V2.StencilEyeOverHair draw list, got center RGB=({browCenterR},{browRendered.Rgba[centerIdx + 1]},{browRendered.Rgba[centerIdx + 2]}).");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2CpuDeformedVerticesIgnoreBindPoseSmoothNormals()
    {
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        void AddCubeFace(Vector3 normal, Vector3 upHint)
        {
            uint baseIdx = (uint)verts.Count;
            Vector3 right = Vector3.Normalize(Vector3.Cross(upHint, normal));
            Vector3 up = Vector3.Normalize(Vector3.Cross(normal, right));
            verts.Add(new(normal - right - up, normal, new(0, 1)));
            verts.Add(new(normal + right - up, normal, new(1, 1)));
            verts.Add(new(normal + right + up, normal, new(1, 0)));
            verts.Add(new(normal - right + up, normal, new(0, 0)));
            indices.AddRange([baseIdx, baseIdx + 2, baseIdx + 1, baseIdx, baseIdx + 3, baseIdx + 2]);
        }

        AddCubeFace(-Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitX, Vector3.UnitY);
        AddCubeFace(-Vector3.UnitX, Vector3.UnitY);
        AddCubeFace( Vector3.UnitY, Vector3.UnitZ);
        AddCubeFace(-Vector3.UnitY, -Vector3.UnitZ);

        var vertsArr = verts.ToArray();
        var indicesArr = indices.ToArray();
        var tex = new SceneTexture("white", 2, 2, Enumerable.Repeat((byte)255, 16).ToArray());
        var mat = new SceneMaterial("BodyCoat", 0, indicesArr.Length, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var camera = new SceneCamera(new(0f, 0f, -18f), Vector3.Zero, Vector3.UnitY, 18f, 0.1f, 80f, VerticalFovDegrees: 25f, LeftHanded: true);
        var lightDir = Vector3.Normalize(new(0.2f, 0.3f, -1f));
        var skewedSmooth = new SceneSmoothNormals(
            vertsArr.Select(v => Vector3.Normalize(v.Normal + new Vector3(0.45f, 0.35f, 0f))).ToArray());

        var bindPoseSnap = new SceneSnapshot(
            vertsArr, indicesArr, [mat], [tex],
            Matrix4x4.Identity, camera, lightDir, smoothNormals: skewedSmooth);
        var deformedVerts = vertsArr.Select(v => v with { Position = v.Position + new Vector3(0.2f, -0.1f, 0f) }).ToArray();

        // Snapshot API must clear stale bind-pose SmoothNormals when CPU deformation replaces vertices.
        var snapViaWithDeformed = bindPoseSnap.WithDeformedVertices(deformedVerts);
        Assert.True(snapViaWithDeformed.HasDynamicVertices);
        Assert.Null(snapViaWithDeformed.SmoothNormals);

        // Even if a dynamic snapshot explicitly carries stale SmoothNormals, ModernV2SceneAnalyzer must ignore them.
        var snapDynamicWithStaleSmooth = snapViaWithDeformed.WithSmoothNormals(skewedSmooth);

        // Non-dynamic control with the same skewed SmoothNormals verifies that SmoothNormals actively alter static outlines.
        var snapStaticWithSkewedSmooth = new SceneSnapshot(
            deformedVerts, indicesArr, [mat], [tex],
            Matrix4x4.Identity, camera, lightDir, smoothNormals: skewedSmooth);

        var bindings = new[] { new OriginalStyleMaterialBinding(new(0.95f, 0.95f, 0.95f)) };
        var outlineVerts = deformedVerts.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray();
        var outlineMats = new[] { new OriginalOutlineMaterial(1.0f, new(0.02f, 0.02f, 0.08f, 1f), DrawEnabled: true) };
        var outline = new OriginalOutlineData(outlineVerts, outlineMats);
        var outlineOpts = new OriginalOutlineOptions(new(0f, 0f, 0f, 1f), Matrix4x4.Identity, camera.Eye, 25f, 1.0f, Eligible: true);
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false)
            {
                SemanticRole = MaterialSemanticRole.Cloth,
                OutlineWidthScale = 1f,
                CharacterOutlineStyle = new CharacterOutlineStyle(0.18f, new Vector4(0.02f, 0.02f, 0.08f, 1f), true),
            },
        };
        var v2Opts = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            Features: new ModernV2FeatureOptions(EnableSmoothNormalOutline: true, EnableEyeOverHairStencil: false),
            LightingFeedback: new ModernV2LightingFeedbackOptions(RimStrength: 0f));
        var baseFrameOpts = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: new(0.96f, 0.96f, 0.96f, 1f),
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = v2Opts,
        };

        var frameCleared = new OriginalFrameScene(new OriginalStyleScene(snapViaWithDeformed, bindings), outline, outlineOpts, baseFrameOpts, flags);
        var frameDynamicWithStale = new OriginalFrameScene(new OriginalStyleScene(snapDynamicWithStaleSmooth, bindings), outline, outlineOpts, baseFrameOpts, flags);
        var frameStaticWithSkewed = new OriginalFrameScene(new OriginalStyleScene(snapStaticWithSkewedSmooth, bindings), outline, outlineOpts, baseFrameOpts, flags);

        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        var resA = RenderOnce(runtime, cache, v2, frameCleared, 192, 192, v2Opts);
        var resB = RenderOnce(runtime, cache, v2, frameDynamicWithStale, 192, 192, v2Opts);
        var resStaticSkewed = RenderOnce(runtime, cache, v2, frameStaticWithSkewed, 192, 192, v2Opts);

        Assert.True(resA.Pixels.AsSpan().SequenceEqual(resB.Pixels),
            "CPU-deformed dynamic snapshots must ignore stale bind-pose SmoothNormals in both outline and surface passes.");
        Assert.False(resA.Pixels.AsSpan().SequenceEqual(resStaticSkewed.Pixels),
            "Control check: non-dynamic skewed SmoothNormals must visibly alter the rendered pixels.");

        int darkOutlinePixels = 0;
        for (int i = 0; i < resA.Pixels.Length; i += 4)
        {
            if (resA.Pixels[i] < 110 && resA.Pixels[i + 1] < 110 && resA.Pixels[i + 2] < 110)
                darkOutlinePixels++;
        }
        Assert.True(darkOutlinePixels >= 40, $"Expected outline fallback to posed normals to draw outline pixels, got {darkOutlinePixels}.");
        AssertZeroDebugErrors(runtime);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2SubTextureSamplesUv1ForMultiplyAndAdditiveModes()
    {
        const int Width = 96;
        const int Height = 96;
        var camera = new SceneCamera(
            new(0f, 0f, -5f), new(0f, 0f, 0f), Vector3.UnitY,
            6f, 0.1f, 60f, VerticalFovDegrees: 45f, LeftHanded: true);

        // 4x4 split SubTexture: left columns (u < 0.5) bright green, right columns (u >= 0.5) bright blue.
        byte[] splitSubTexPixels = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int idx = (y * 4 + x) * 4;
                bool rightHalf = x >= 2;
                splitSubTexPixels[idx + 0] = 20;
                splitSubTexPixels[idx + 1] = rightHalf ? (byte)20 : (byte)255;
                splitSubTexPixels[idx + 2] = rightHalf ? (byte)255 : (byte)20;
                splitSubTexPixels[idx + 3] = 255;
            }
        }
        var whiteTex = new SceneTexture("subtex-white", 2, 2, Enumerable.Repeat((byte)255, 16).ToArray());
        var splitSubTex = new SceneTexture("subtex-split", 4, 4, splitSubTexPixels);

        // Quad whose UV0 always points at right/blue half (0.85, 0.5), while UV1 chooses the sampled half.
        var uv0 = new Vector2(0.85f, 0.5f);
        var verts = new SceneVertex[]
        {
            new(new(-1.5f, -1.5f, 0f), -Vector3.UnitZ, uv0),
            new(new( 1.5f, -1.5f, 0f), -Vector3.UnitZ, uv0),
            new(new( 1.5f,  1.5f, 0f), -Vector3.UnitZ, uv0),
            new(new(-1.5f,  1.5f, 0f), -Vector3.UnitZ, uv0),
        };
        uint[] indices = [0, 2, 1, 0, 3, 2];
        var lightDir = Vector3.Normalize(new(0f, 0.2f, -1f));
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth } };
        var frameOpts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(
                ModernV2ToneMappingMode.GtUchimura,
                Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: false)),
        };

        (byte R, byte G, byte B) RenderCenter(int diffuseTex, Vector4 diffuseCol, float uv1U, bool subTexAdditive)
        {
            var uv1Vec = new Vector4(uv1U, 0.5f, 0f, 0f);
            var addUvs = new SceneAdditionalUvs(1, Enumerable.Repeat(new SceneAdditionalUvVertex(uv1Vec, Vector4.Zero, Vector4.Zero, Vector4.Zero), 4).ToArray());
            var mat = new SceneMaterial("SubTexQuad", 0, 6, diffuseCol, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: diffuseTex);
            var snap = new SceneSnapshot(verts, indices, [mat], [whiteTex, splitSubTex], Matrix4x4.Identity, camera, lightDir, additionalUvs: addUvs);
            var binding = new OriginalStyleMaterialBinding(new(diffuseCol.X, diffuseCol.Y, diffuseCol.Z), SphereTexture: 1, SphereMode: OriginalSphereMode.SubTexture)
            {
                SubTextureAdditive = subTexAdditive,
            };
            var frame = new OriginalFrameScene(new OriginalStyleScene(snap, [binding]), null, null, frameOpts, flags);
            using var renderer = new D3D12FrameRenderer();
            var rendered = renderer.Render(frame, Width, Height);
            Assert.True(renderer.ModernV2Statistics!.Active);
            Assert.Empty(renderer.LastDebugMessages);
            int idx = ((Height / 2) * Width + (Width / 2)) * 4;
            return (rendered.Rgba[idx], rendered.Rgba[idx + 1], rendered.Rgba[idx + 2]);
        }

        // 1. Multiply mode with UV1 pointing left (green), even though UV0 points right (blue): center must be strongly green.
        var mul = RenderCenter(diffuseTex: 0, Vector4.One, uv1U: 0.15f, subTexAdditive: false);
        Assert.True(mul.G >= mul.R + 40 && mul.G >= mul.B + 40,
            $"Expected Multiply SubTexture to sample UV1 green half, got RGB=({mul.R},{mul.G},{mul.B}).");

        // 2. Additive mode with red diffuse + UV1 pointing right (blue): must retain red base AND add blue.
        var add = RenderCenter(diffuseTex: 0, new(0.65f, 0.05f, 0.05f, 1f), uv1U: 0.85f, subTexAdditive: true);
        Assert.True(add.R >= 60 && add.B >= 80,
            $"Expected Additive SubTexture to add UV1 blue over red diffuse, got RGB=({add.R},{add.G},{add.B}).");

        // 3. No-diffuse SubTexture with SubTextureAdditive=true must fall back to multiply (Forward parity).
        var noDiff = RenderCenter(diffuseTex: -1, Vector4.One, uv1U: 0.15f, subTexAdditive: true);
        Assert.True(noDiff.G >= noDiff.R + 40 && noDiff.G >= noDiff.B + 40,
            $"Expected no-diffuse SubTexture to always multiply UV1 sample, got RGB=({noDiff.R},{noDiff.G},{noDiff.B}).");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2TextureMorphPreservesDiffuseWeightSemanticsAndAppliesToonMorph()
    {
        const int Width = 96;
        const int Height = 96;
        var camera = new SceneCamera(
            new(0f, 0f, -5f), new(0f, 0f, 0f), Vector3.UnitY,
            6f, 0.1f, 60f, VerticalFovDegrees: 45f, LeftHanded: true);

        byte[] solidTex(byte r, byte g, byte b, byte a) =>
        [
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
        ];
        var greenTex = new SceneTexture("morph-green", 4, 4, solidTex(20, 255, 20, 255));
        var whiteTex = new SceneTexture("morph-white", 4, 4, solidTex(255, 255, 255, 255));
        var grayToonTex = new SceneTexture("morph-toon-gray", 4, 4, solidTex(140, 140, 140, 255));

        var verts = new SceneVertex[]
        {
            new(new(-1.5f, -1.5f, 0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 1.5f, -1.5f, 0f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 1.5f,  1.5f, 0f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.5f,  1.5f, 0f), -Vector3.UnitZ, new(0f, 0f)),
        };
        uint[] indices = [0, 2, 1, 0, 3, 2];
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth } };
        var frameOpts = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal, false, false,
            BackgroundColor: new(0f, 0f, 0f, 1f),
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(
                ModernV2ToneMappingMode.GtUchimura,
                Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: false)),
        };

        (byte R, byte G, byte B, byte A) RenderCenter(
            int diffuseTex,
            int toonTex,
            Vector3 lightDir,
            Vector3 toonShadowColor,
            OriginalMaterialTextureFactors factors)
        {
            var mat = new SceneMaterial(
                "MorphQuad", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 8f,
                DiffuseTexture: diffuseTex, ToonTexture: toonTex);
            var snap = new SceneSnapshot(verts, indices, [mat], [greenTex, whiteTex, grayToonTex], Matrix4x4.Identity, camera, lightDir);
            var binding = new OriginalStyleMaterialBinding(toonShadowColor)
            {
                TextureFactors = factors,
            };
            var frame = new OriginalFrameScene(new OriginalStyleScene(snap, [binding]), null, null, frameOpts, flags);
            using var renderer = new D3D12FrameRenderer();
            var rendered = renderer.Render(frame, Width, Height);
            Assert.True(renderer.ModernV2Statistics!.Active);
            Assert.Empty(renderer.LastDebugMessages);
            int idx = ((Height / 2) * Width + (Width / 2)) * 4;
            return (rendered.Rgba[idx], rendered.Rgba[idx + 1], rendered.Rgba[idx + 2], rendered.Rgba[idx + 3]);
        }

        // 1. Diffuse texture morph W=0: raw alpha stays 255 (not discarded to black background), RGB blends to neutral white (1,1,1).
        var w0Factors = new OriginalMaterialTextureFactors(
            new(new Vector4(1f, 1f, 1f, 0f), Vector4.Zero),
            OriginalTextureFactor.Identity,
            OriginalTextureFactor.Identity);
        var diffW0 = RenderCenter(
            diffuseTex: 0,
            toonTex: -1,
            lightDir: -Vector3.UnitZ,
            toonShadowColor: new(0.5f, 0.5f, 0.5f),
            factors: w0Factors);
        Assert.True(diffW0.R >= 140 && diffW0.G >= 140 && diffW0.B >= 140 && Math.Abs(diffW0.R - diffW0.G) <= 25,
            $"Expected diffuse morph W=0 to keep raw alpha and blend green texture to neutral white, got RGBA=({diffW0.R},{diffW0.G},{diffW0.B},{diffW0.A}).");

        // 2. Toon morph on fallback ToonShadowColor (shadowed back-lit quad, toonTex = -1): must tint blue strongly over baseline.
        var toonBlueShift = new OriginalMaterialTextureFactors(
            OriginalTextureFactor.Identity,
            OriginalTextureFactor.Identity,
            new(new Vector4(0.1f, 0.1f, 1.0f, 1.0f), new Vector4(0f, 0f, 0.45f, 0f)));
        var fallbackBase = RenderCenter(
            diffuseTex: 1,
            toonTex: -1,
            lightDir: Vector3.UnitZ,
            toonShadowColor: new(0.45f, 0.45f, 0.45f),
            factors: OriginalMaterialTextureFactors.Identity);
        var fallbackMorphed = RenderCenter(
            diffuseTex: 1,
            toonTex: -1,
            lightDir: Vector3.UnitZ,
            toonShadowColor: new(0.45f, 0.45f, 0.45f),
            factors: toonBlueShift);
        Assert.True(fallbackMorphed.B >= fallbackMorphed.R + 25 && fallbackMorphed.B >= fallbackBase.B + 15,
            $"Expected toon morph on fallback ToonShadowColor to boost blue shadow tint, baseline={fallbackBase}, morphed={fallbackMorphed}.");

        // 3. Toon morph on PMX toon ramp texture (shadowed back-lit quad, toonTex = 2): must tint red strongly over baseline.
        var toonRedShift = new OriginalMaterialTextureFactors(
            OriginalTextureFactor.Identity,
            OriginalTextureFactor.Identity,
            new(new Vector4(1.0f, 0.1f, 0.1f, 1.0f), new Vector4(0.4f, 0f, 0f, 0f)));
        var rampBase = RenderCenter(
            diffuseTex: 1,
            toonTex: 2,
            lightDir: Vector3.UnitZ,
            toonShadowColor: new(0.5f, 0.5f, 0.5f),
            factors: OriginalMaterialTextureFactors.Identity);
        var rampMorphed = RenderCenter(
            diffuseTex: 1,
            toonTex: 2,
            lightDir: Vector3.UnitZ,
            toonShadowColor: new(0.5f, 0.5f, 0.5f),
            factors: toonRedShift);
        Assert.True(rampMorphed.R >= rampMorphed.B + 25 && rampMorphed.R >= rampBase.R + 15,
            $"Expected toon morph on PMX toon ramp texture to boost red shadow tint, baseline={rampBase}, morphed={rampMorphed}.");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2DeferredOutlineWeightsUseStaticViewWithoutMaterializingCpuDeformation()
    {
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        void AddCubeFace(Vector3 normal, Vector3 upHint)
        {
            uint baseIdx = (uint)verts.Count;
            Vector3 right = Vector3.Normalize(Vector3.Cross(upHint, normal));
            Vector3 up = Vector3.Normalize(Vector3.Cross(normal, right));
            verts.Add(new(normal - right - up, normal, new(0, 1)));
            verts.Add(new(normal + right - up, normal, new(1, 1)));
            verts.Add(new(normal + right + up, normal, new(1, 0)));
            verts.Add(new(normal - right + up, normal, new(0, 0)));
            indices.AddRange([baseIdx, baseIdx + 2, baseIdx + 1, baseIdx, baseIdx + 3, baseIdx + 2]);
        }

        AddCubeFace(-Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitX, Vector3.UnitY);
        AddCubeFace(-Vector3.UnitX, Vector3.UnitY);
        AddCubeFace( Vector3.UnitY, Vector3.UnitZ);
        AddCubeFace(-Vector3.UnitY, -Vector3.UnitZ);

        var vertsArr = verts.ToArray();
        var indicesArr = indices.ToArray();
        var tex = new SceneTexture("white-def", 2, 2, Enumerable.Repeat((byte)255, 16).ToArray());
        var mat = new SceneMaterial("BodyCoat", 0, indicesArr.Length, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var camera = new SceneCamera(new(0f, 0f, -18f), Vector3.Zero, Vector3.UnitY, 18f, 0.1f, 80f, VerticalFovDegrees: 25f, LeftHanded: true);
        var restSnap = new SceneSnapshot(vertsArr, indicesArr, [mat], [tex], Matrix4x4.Identity, camera, Vector3.Normalize(new(0.2f, 0.3f, -1f)));
        var baseOutline = new OriginalOutlineData(
            vertsArr.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray(),
            [new OriginalOutlineMaterial(1.0f, new(0.02f, 0.02f, 0.08f, 1f), DrawEnabled: true)]);
        var outlineOpts = new OriginalOutlineOptions(new(0f, 0f, 0f, 1f), Matrix4x4.Identity, camera.Eye, 25f, 1.0f, Eligible: true);
        var skinModel = new SceneSkinningModel(
            vertsArr,
            Enumerable.Repeat(new SceneSkinBinding(SceneSkinKind.Bdef1, 0, -1, -1, -1, Vector4.UnitX), vertsArr.Length).ToArray(),
            [],
            boneCount: 1);
        var withDeferredSurface = typeof(OriginalOutlineData).GetMethod(
            "WithDeferredSurface",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        var bindings = new[] { new OriginalStyleMaterialBinding(new(0.95f, 0.95f, 0.95f)) };
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth, OutlineWidthScale = 1f } };
        var frameOpts = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: new(0.96f, 0.96f, 0.96f, 1f),
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = new ModernV2Options(
                ModernV2ToneMappingMode.GtUchimura,
                Features: new ModernV2FeatureOptions(EnableSmoothNormalOutline: true, EnableEyeOverHairStencil: false)),
        };

        using var renderer = new D3D12FrameRenderer();
        for (int f = 0; f < 2; f++)
        {
            var deformation = new SceneDeformation(
                skinModel,
                [Matrix4x4.CreateTranslation(f * 0.25f, 0f, 0f)],
                [],
                [],
                [],
                null,
                static () => throw new InvalidOperationException("Must not materialize CPU reference."));
            var deferredSnap = restSnap.WithDeferredDeformation(deformation);
            var deferredOutline = (OriginalOutlineData)withDeferredSurface.Invoke(baseOutline, [deferredSnap])!;
            var frame = new OriginalFrameScene(new OriginalStyleScene(deferredSnap, bindings), deferredOutline, outlineOpts, frameOpts, flags);

            var rendered = renderer.Render(frame, 160, 160);
            Assert.True(renderer.ModernV2Statistics!.Active);
            Assert.Empty(renderer.LastDebugMessages);
            Assert.False(deformation.IsMaterialized);
            Assert.Contains(rendered.Rgba, static b => b < 110);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2OutlinePreservesAuthoredColorAlphaAndFadesOutAtZero()
    {
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        void AddCubeFace(Vector3 normal, Vector3 upHint)
        {
            uint baseIdx = (uint)verts.Count;
            Vector3 right = Vector3.Normalize(Vector3.Cross(upHint, normal));
            Vector3 up = Vector3.Normalize(Vector3.Cross(normal, right));
            verts.Add(new(normal - right - up, normal, new(0, 1)));
            verts.Add(new(normal + right - up, normal, new(1, 1)));
            verts.Add(new(normal + right + up, normal, new(1, 0)));
            verts.Add(new(normal - right + up, normal, new(0, 0)));
            indices.AddRange([baseIdx, baseIdx + 2, baseIdx + 1, baseIdx, baseIdx + 3, baseIdx + 2]);
        }

        AddCubeFace(-Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitX, Vector3.UnitY);
        AddCubeFace(-Vector3.UnitX, Vector3.UnitY);
        AddCubeFace( Vector3.UnitY, Vector3.UnitZ);
        AddCubeFace(-Vector3.UnitY, -Vector3.UnitZ);

        var vertsArr = verts.ToArray();
        var indicesArr = indices.ToArray();
        var tex = new SceneTexture("white-alpha", 2, 2, Enumerable.Repeat((byte)255, 16).ToArray());
        var mat = new SceneMaterial("BodyCoat", 0, indicesArr.Length, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var camera = new SceneCamera(new(0f, 0f, -18f), Vector3.Zero, Vector3.UnitY, 18f, 0.1f, 80f, VerticalFovDegrees: 25f, LeftHanded: true);
        var snap = new SceneSnapshot(vertsArr, indicesArr, [mat], [tex], Matrix4x4.Identity, camera, Vector3.Normalize(new(0.2f, 0.3f, -1f)))
            .WithSmoothNormals(SmoothNormalBaker.Bake(vertsArr, indicesArr));
        var bindings = new[] { new OriginalStyleMaterialBinding(new(0.95f, 0.95f, 0.95f)) };
        var oVerts = vertsArr.Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray();
        var outlineOpts = new OriginalOutlineOptions(new(0f, 0f, 0f, 1f), Matrix4x4.Identity, camera.Eye, 25f, 1.0f, Eligible: true);
        var v2Opts = new ModernV2Options(
            ModernV2ToneMappingMode.GtUchimura,
            LightingFeedback: new ModernV2LightingFeedbackOptions(RimStrength: 0f));
        var frameOpts = new OriginalFrameOptions(
            OriginalAlphaBlendMode.Normal, true, false,
            BackgroundColor: new(0.96f, 0.96f, 0.96f, 1f),
            PipelineMode: RenderPipelineMode.ModernV2)
        {
            ModernV2 = v2Opts,
        };

        OriginalFrameScene BuildFrame(float matAlpha, CharacterOutlineStyle? styleOverride)
        {
            var oMats = new[] { new OriginalOutlineMaterial(1.0f, new(0.02f, 0.02f, 0.08f, matAlpha), DrawEnabled: true) };
            var flags = new[]
            {
                new OriginalFrameMaterialFlags(false, false, false)
                {
                    SemanticRole = MaterialSemanticRole.Cloth,
                    OutlineWidthScale = 1f,
                    CharacterOutlineStyle = styleOverride,
                },
            };
            return new OriginalFrameScene(new OriginalStyleScene(snap, bindings), new OriginalOutlineData(oVerts, oMats), outlineOpts, frameOpts, flags);
        }

        static List<int> CollectDarkOutlineIndices(byte[] rgba)
        {
            var list = new List<int>();
            for (int i = 0; i < rgba.Length; i += 4)
            {
                if (rgba[i] < 110 && rgba[i + 1] < 110 && rgba[i + 2] < 110)
                    list.Add(i);
            }
            return list;
        }

        static double AvgLumaAt(byte[] rgba, List<int> offsets)
        {
            double sum = 0;
            foreach (int i in offsets)
                sum += 0.2126 * rgba[i] + 0.7152 * rgba[i + 1] + 0.0722 * rgba[i + 2];
            return sum / offsets.Count;
        }

        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        var opaqueMat = RenderOnce(runtime, cache, v2, BuildFrame(1.0f, null), 256, 256, v2Opts);
        var zeroMat = RenderOnce(runtime, cache, v2, BuildFrame(0.0f, null), 256, 256, v2Opts);
        var zeroStyle = RenderOnce(runtime, cache, v2,
            BuildFrame(1.0f, new CharacterOutlineStyle(0.18f, new Vector4(0.02f, 0.02f, 0.08f, 0.0f), true)),
            256, 256, v2Opts);
        var partialStyle = RenderOnce(runtime, cache, v2,
            BuildFrame(1.0f, new CharacterOutlineStyle(0.18f, new Vector4(0.02f, 0.02f, 0.08f, 0.35f), true)),
            256, 256, v2Opts);

        var opaqueIndices = CollectDarkOutlineIndices(opaqueMat.Pixels);
        var zeroMatIndices = CollectDarkOutlineIndices(zeroMat.Pixels);
        var zeroStyleIndices = CollectDarkOutlineIndices(zeroStyle.Pixels);

        Assert.True(opaqueIndices.Count >= 60, $"Expected opaque outline pixels >= 60, got {opaqueIndices.Count}.");
        Assert.True(zeroMatIndices.Count <= 4, $"Expected OriginalOutlineMaterial alpha=0 outline pixels <= 4, got {zeroMatIndices.Count}.");
        Assert.True(zeroStyleIndices.Count <= 4, $"Expected CharacterOutlineStyle alpha=0 outline pixels <= 4, got {zeroStyleIndices.Count}.");

        double opaqueLuma = AvgLumaAt(opaqueMat.Pixels, opaqueIndices);
        double zeroLuma = AvgLumaAt(zeroStyle.Pixels, opaqueIndices);
        double partialLuma = AvgLumaAt(partialStyle.Pixels, opaqueIndices);
        Assert.True(partialLuma >= opaqueLuma + 20.0 && partialLuma <= zeroLuma - 15.0,
            $"Expected alpha=0.35 outline border luma strictly between opaque and transparent (opaque={opaqueLuma:F1}, partial={partialLuma:F1}, zero={zeroLuma:F1}).");
        AssertZeroDebugErrors(runtime);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2AlphaTexturedHairPreservesEyeOverHairCompositing()
    {
        const int Width = 128;
        const int Height = 96;
        var camera = new SceneCamera(
            new(0f, 0f, -5f), new(0f, 0f, 0f), Vector3.UnitY,
            6f, 0.1f, 60f, VerticalFovDegrees: 45f, LeftHanded: true);

        byte[] solidTex(byte r, byte g, byte b, byte a) =>
        [
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
            r, g, b, a, r, g, b, a, r, g, b, a, r, g, b, a,
        ];
        // Keep bottom-right 2x2 quadrant completely opaque (a=255 across mip0 & mip1), with texel (0,0) partial alpha (a=128) so IsTranslucentMaterial routes hair to TranslucentDraws.
        byte[] alphaHairTexPixels = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int i = (y * 4 + x) * 4;
                alphaHairTexPixels[i + 0] = 25;
                alphaHairTexPixels[i + 1] = 40;
                alphaHairTexPixels[i + 2] = 210;
                alphaHairTexPixels[i + 3] = (x == 0 && y == 0) ? (byte)128 : (byte)255;
            }
        }

        var whiteTex = new SceneTexture("eye-hair-white", 4, 4, solidTex(255, 255, 255, 255));
        var alphaHairTex = new SceneTexture("eye-hair-partial", 4, 4, alphaHairTexPixels);

        var verts = new SceneVertex[]
        {
            // Material 0: Face skin (z = 0.30)
            new(new(-1.8f, -1.8f, 0.30f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 1.8f, -1.8f, 0.30f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 1.8f,  1.8f, 0.30f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-1.8f,  1.8f, 0.30f), -Vector3.UnitZ, new(0f, 0f)),
            // Material 1: Bright yellow Eyebrow in front of face, behind bangs (z = 0.15)
            new(new(-0.9f, -0.9f, 0.15f), -Vector3.UnitZ, new(0f, 1f)),
            new(new( 0.9f, -0.9f, 0.15f), -Vector3.UnitZ, new(1f, 1f)),
            new(new( 0.9f,  0.9f, 0.15f), -Vector3.UnitZ, new(1f, 0f)),
            new(new(-0.9f,  0.9f, 0.15f), -Vector3.UnitZ, new(0f, 0f)),
            // Material 2: Alpha-textured dark blue Hair bangs in front (z = -0.30); UVs stay in opaque bottom-right quadrant (a=255).
            new(new(-1.4f, -1.4f, -0.30f), -Vector3.UnitZ, new(0.55f, 0.95f)),
            new(new( 1.4f, -1.4f, -0.30f), -Vector3.UnitZ, new(0.95f, 0.95f)),
            new(new( 1.4f,  1.4f, -0.30f), -Vector3.UnitZ, new(0.95f, 0.55f)),
            new(new(-1.4f,  1.4f, -0.30f), -Vector3.UnitZ, new(0.55f, 0.55f)),
        };
        uint[] indices = [0, 2, 1, 0, 3, 2, 4, 6, 5, 4, 7, 6, 8, 10, 9, 8, 11, 10];
        var mats = new[]
        {
            new SceneMaterial("FaceSkin", 0, 6, new(0.95f, 0.85f, 0.80f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("Eyebrow", 6, 6, new(1.0f, 0.95f, 0.10f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0),
            new SceneMaterial("AlphaHairBangs", 12, 6, new(0.10f, 0.18f, 0.90f, 1f), Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 1, AlphaCutoff: 0f),
        };
        var snap = new SceneSnapshot(verts, indices, mats, [whiteTex, alphaHairTex], Matrix4x4.Identity, camera, Vector3.Normalize(new(0f, 0.2f, -1f)));
        var bindings = new[]
        {
            new OriginalStyleMaterialBinding(new(0.85f, 0.72f, 0.68f)),
            new OriginalStyleMaterialBinding(new(0.95f, 0.90f, 0.10f)),
            new OriginalStyleMaterialBinding(new(0.10f, 0.16f, 0.82f)),
        };
        var flags = new[]
        {
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Face },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Eyebrow },
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Hair },
        };

        OriginalFrameScene Build(bool enableEyeOverHair) => new(
            new OriginalStyleScene(snap, bindings),
            null,
            null,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = new ModernV2Options(
                    ModernV2ToneMappingMode.GtUchimura,
                    Features: new ModernV2FeatureOptions(EnableEyeOverHairStencil: enableEyeOverHair, EyeOverHairOpacity: 0.75f),
                    LightingFeedback: new ModernV2LightingFeedbackOptions(HairAnisotropicSpecularStrength: 0f)),
            },
            flags);

        var frameOff = Build(false);
        var frameOn = Build(true);
        Assert.True(OriginalStyleHelpers.IsTranslucentMaterial(frameOn, 2));

        using var renderer = new D3D12FrameRenderer();
        var offImg = renderer.Render(frameOff, Width, Height);
        Assert.Empty(renderer.LastDebugMessages);
        var onImg = renderer.Render(frameOn, Width, Height);
        Assert.Empty(renderer.LastDebugMessages);

        int cIdx = ((Height / 2) * Width + (Width / 2)) * 4;
        byte offR = offImg.Rgba[cIdx], offG = offImg.Rgba[cIdx + 1], offB = offImg.Rgba[cIdx + 2];
        byte onR = onImg.Rgba[cIdx], onG = onImg.Rgba[cIdx + 1], onB = onImg.Rgba[cIdx + 2];

        Assert.True(offB >= offR + 30 && offR < 80,
            $"Expected alpha-textured bangs to cover eyebrow when EnableEyeOverHairStencil=false, got RGB=({offR},{offG},{offB}).");
        Assert.True(onR >= offR + 40 && onG >= offG + 40,
            $"Expected yellow eyebrow to composite through alpha-textured hair when EnableEyeOverHairStencil=true, off=({offR},{offG},{offB}), on=({onR},{onG},{onB}).");
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void ModernV2DisableSmoothNormalOutlineSuppressesSuppliedSmoothNormals()
    {
        var verts = new List<SceneVertex>();
        var indices = new List<uint>();
        void AddCubeFace(Vector3 normal, Vector3 upHint)
        {
            uint baseIdx = (uint)verts.Count;
            Vector3 right = Vector3.Normalize(Vector3.Cross(upHint, normal));
            Vector3 up = Vector3.Normalize(Vector3.Cross(normal, right));
            verts.Add(new(normal - right - up, normal, new(0, 1)));
            verts.Add(new(normal + right - up, normal, new(1, 1)));
            verts.Add(new(normal + right + up, normal, new(1, 0)));
            verts.Add(new(normal - right + up, normal, new(0, 0)));
            indices.AddRange([baseIdx, baseIdx + 2, baseIdx + 1, baseIdx, baseIdx + 3, baseIdx + 2]);
        }

        AddCubeFace(-Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitZ, Vector3.UnitY);
        AddCubeFace( Vector3.UnitX, Vector3.UnitY);
        AddCubeFace(-Vector3.UnitX, Vector3.UnitY);
        AddCubeFace( Vector3.UnitY, Vector3.UnitZ);
        AddCubeFace(-Vector3.UnitY, -Vector3.UnitZ);

        var vertsArr = verts.ToArray();
        var indicesArr = indices.ToArray();
        var tex = new SceneTexture("white-sn-gate", 2, 2, Enumerable.Repeat((byte)255, 16).ToArray());
        var mat = new SceneMaterial("BodyCoat", 0, indicesArr.Length, Vector4.One, Vector3.Zero, Vector3.Zero, 8f, DiffuseTexture: 0);
        var camera = new SceneCamera(new(0f, 0f, -18f), Vector3.Zero, Vector3.UnitY, 18f, 0.1f, 80f, VerticalFovDegrees: 25f, LeftHanded: true);
        var lightDir = Vector3.Normalize(new(0.2f, 0.3f, -1f));
        var skewedSmooth = new SceneSmoothNormals(
            vertsArr.Select(v => Vector3.Normalize(v.Normal + new Vector3(0.45f, 0.35f, 0f))).ToArray());

        var snapNoSmooth = new SceneSnapshot(vertsArr, indicesArr, [mat], [tex], Matrix4x4.Identity, camera, lightDir);
        var snapWithSmooth = snapNoSmooth.WithSmoothNormals(skewedSmooth);

        var bindings = new[] { new OriginalStyleMaterialBinding(new(0.95f, 0.95f, 0.95f)) };
        // Mix Expand (sides/front) and Inward (top/bottom) so VertexExtrasBuffer stays exercised even when EnableSmoothNormalOutline=false.
        var oVerts = vertsArr.Select((v, idx) => new OriginalOutlineVertex(
            v.Position, v.Normal, idx >= 16 ? OriginalOutlineVertexMode.Inward : OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray();
        var oMats = new[] { new OriginalOutlineMaterial(1.0f, new(0.02f, 0.02f, 0.08f, 1f), DrawEnabled: true) };
        var outline = new OriginalOutlineData(oVerts, oMats);
        var outlineOpts = new OriginalOutlineOptions(new(0f, 0f, 0f, 1f), Matrix4x4.Identity, camera.Eye, 25f, 1.0f, Eligible: true);
        var flags = new[] { new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Cloth, OutlineWidthScale = 1f } };

        ModernV2Options MakeV2(bool enableSmooth) => new(
            ModernV2ToneMappingMode.GtUchimura,
            Features: new ModernV2FeatureOptions(EnableSmoothNormalOutline: enableSmooth, EnableEyeOverHairStencil: false),
            LightingFeedback: new ModernV2LightingFeedbackOptions(RimStrength: 0f));
        OriginalFrameScene MakeFrame(SceneSnapshot snap, bool enableSmooth) => new(
            new OriginalStyleScene(snap, bindings),
            outline,
            outlineOpts,
            new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: new(0.96f, 0.96f, 0.96f, 1f), PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = MakeV2(enableSmooth),
            },
            flags);

        using var runtime = new D3D12GpuRuntime();
        using var cache = new D3D12GpuCache(runtime);
        using var v2 = new ModernV2Renderer(runtime, cache);

        var enabledWithSmooth = RenderOnce(runtime, cache, v2, MakeFrame(snapWithSmooth, true), 192, 192, MakeV2(true));
        var disabledWithSmooth = RenderOnce(runtime, cache, v2, MakeFrame(snapWithSmooth, false), 192, 192, MakeV2(false));
        var disabledWithoutSmooth = RenderOnce(runtime, cache, v2, MakeFrame(snapNoSmooth, false), 192, 192, MakeV2(false));

        Assert.True(disabledWithSmooth.Pixels.AsSpan().SequenceEqual(disabledWithoutSmooth.Pixels),
            "Setting EnableSmoothNormalOutline=false must suppress supplied SceneSmoothNormals on static models.");
        Assert.False(disabledWithSmooth.Pixels.AsSpan().SequenceEqual(enabledWithSmooth.Pixels),
            "Control check: EnableSmoothNormalOutline=true must actively apply supplied SceneSmoothNormals.");

        int darkOutlinePixels = 0;
        for (int i = 0; i < disabledWithSmooth.Pixels.Length; i += 4)
        {
            if (disabledWithSmooth.Pixels[i] < 110 && disabledWithSmooth.Pixels[i + 1] < 110 && disabledWithSmooth.Pixels[i + 2] < 110)
                darkOutlinePixels++;
        }
        Assert.True(darkOutlinePixels >= 20, $"Expected outline fallback to vertex normals when smooth normals disabled, got {darkOutlinePixels}.");
        AssertZeroDebugErrors(runtime);
    }
}
