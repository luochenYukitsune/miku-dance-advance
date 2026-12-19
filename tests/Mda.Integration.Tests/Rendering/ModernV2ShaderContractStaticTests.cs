// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>
/// Pure CPU static and offline DXC SM6.0 contract gate for Modern V2 (Direction C):
/// - Verifies the complete 23-file embedded Modern V2 HLSL/HLSLI manifest and isolation from V1.
/// - Compiles OIT, GroundShadow, and Standard-Z/Depth Outline SM6.0 shader variants via isolated DXC without any GPU device.
/// - Audits exact C# &lt;-&gt; HLSL ABI parity for semantic/surface/material/frame/tonemap/sampler constants and cbuffer/struct layouts.
/// - Guards Direction C hard-line invariants for faces, eyes, skin, hair, and lightweight fine outlines.
/// </summary>
public sealed class ModernV2ShaderContractStaticTests
{
    private static readonly string[] ExpectedEmbeddedV2Shaders =
    [
        "BasePass.hlsl",
        "Common.hlsli",
        "GroundShadow.hlsl",
        "LightingFeedback.hlsli",
        "MaterialCommon.hlsli",
        "NativeTaaHdr.hlsl",
        "OutlinePass.hlsl",
        "PostBloom.hlsl",
        "PostContactShadow.hlsl",
        "PostDepthRim.hlsl",
        "PostExtractReactive.hlsl",
        "PostResolveMsaa.hlsl",
        "PostSsaoGtao.hlsl",
        "PostToneMap.hlsl",
        "RenderScaleFilter.hlsl",
        "ShaderInterop.hlsli",
        "ShadowDepth.hlsl",
        "ShadowSampling.hlsli",
        "SkyBackground.hlsl",
        "SurfaceContract.hlsli",
        "SurfacePbr.hlsli",
        "TransparencyOit.hlsl",
        "TransparencyOitCommon.hlsli",
    ];

    [Fact]
    public void EmbeddedModernV2ShaderManifestCoversAll23ShadersAndRemainsIsolatedFromV1()
    {
        var v1Names = D3D12EmbeddedShaders.ListEmbeddedShaderNames();
        Assert.Equal(52, v1Names.Count);

        var v2Names = ModernV2ShaderLibrary.ListEmbeddedV2ShaderNames();
        Assert.Equal(23, v2Names.Count);
        Assert.Equal(ExpectedEmbeddedV2Shaders, v2Names);

        foreach (string shaderName in v2Names)
        {
            string source = ModernV2ShaderLibrary.ReadEmbedded(shaderName);
            Assert.False(string.IsNullOrWhiteSpace(source), $"Embedded Modern V2 shader '{shaderName}' must not be empty.");
        }

        // Verify all Modern V2 manifest resources stay strictly scoped to ModernV2ShaderLibrary.ResourcePrefix.
        var assemblyResources = typeof(ModernV2ShaderLibrary).Assembly.GetManifestResourceNames();
        int prefixedCount = assemblyResources.Count(static n => n.StartsWith(ModernV2ShaderLibrary.ResourcePrefix, StringComparison.Ordinal));
        Assert.Equal(ExpectedEmbeddedV2Shaders.Length, prefixedCount);
    }

    [Fact]
    public void DxcCompilesOitGroundShadowAndOutlineVariantsInSm60WithCacheReuse()
    {
        var (compiler, tempRoot) = CreateIsolatedDxcCompiler();
        try
        {
            var includeSource = ModernV2ShaderLibrary.SharedIncludeSource;

            (string File, string Entry, string Profile, Dictionary<string, string?>? Defines)[] targets =
            [
                ("TransparencyOit.hlsl", "VSFullScreen", "vs_6_0", null),
                ("TransparencyOit.hlsl", "CSOitClear", "cs_6_0", null),
                ("TransparencyOit.hlsl", "CSOitComposite", "cs_6_0", null),
                ("TransparencyOit.hlsl", "PSOitResolve", "ps_6_0", null),
                ("TransparencyOit.hlsl", "PSOitResolve", "ps_6_0", new() { ["MDA_V2_OIT_MSAA"] = "1" }),
                ("BasePass.hlsl", "PSOitGather", "ps_6_0", new() { ["MDA_V2_OIT_GATHER"] = "1" }),
                ("BasePass.hlsl", "PSOitGather", "ps_6_0", new() { ["MDA_V2_OIT_GATHER"] = "1", ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" }),
                ("BasePass.hlsl", "PSOitGather", "ps_6_0", new() { ["MDA_V2_OIT_GATHER"] = "1", ["MDA_V2_OIT_MSAA"] = "1" }),
                ("BasePass.hlsl", "PSOitGather", "ps_6_0", new() { ["MDA_V2_OIT_GATHER"] = "1", ["MDA_V2_OIT_MSAA"] = "1", ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" }),
                ("GroundShadow.hlsl", "VSGroundShadow", "vs_6_0", null),
                ("GroundShadow.hlsl", "PSGroundShadow", "ps_6_0", null),
                ("OutlinePass.hlsl", "VSOutline", "vs_6_0", new() { ["MDA_STANDARD_Z"] = "1" }),
                ("OutlinePass.hlsl", "VSOutline", "vs_6_0", new() { ["MDA_STANDARD_Z"] = "1", ["MDA_V2_HAS_VERTEX_EXTRAS"] = "1" }),
                ("OutlinePass.hlsl", "PSOutlineDepth", "ps_6_0", null),
            ];

            var cacheKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in targets)
            {
                DxcCompilationResult result = CompileTarget(compiler, includeSource, target.File, target.Entry, target.Profile, target.Defines);
                Assert.True(result.Dxil.Length > 32, $"Expected valid DXIL for {target.File}:{target.Entry} ({target.Profile}).");
                Assert.Equal("DXBC"u8.ToArray(), result.Dxil[..4]);
                Assert.False(result.CacheHit, $"Expected cold compile miss for {target.File}:{target.Entry}.");
                Assert.True(cacheKeys.Add(result.CacheKey), $"Expected distinct cache key for {target.File}:{target.Entry}.");
            }

            int coldInvocations = compiler.CompileInvocationCount;
            Assert.Equal(targets.Length, coldInvocations);

            // Re-compiling representative OIT, GroundShadow, and Outline targets must hit the cache with zero extra DXC calls.
            var warmTargets = new (string File, string Entry, string Profile, Dictionary<string, string?>? Defines)[]
            {
                ("TransparencyOit.hlsl", "CSOitComposite", "cs_6_0", null),
                ("TransparencyOit.hlsl", "PSOitResolve", "ps_6_0", new() { ["MDA_V2_OIT_MSAA"] = "1" }),
                ("BasePass.hlsl", "PSOitGather", "ps_6_0", new() { ["MDA_V2_OIT_GATHER"] = "1", ["MDA_V2_OIT_MSAA"] = "1" }),
                ("GroundShadow.hlsl", "PSGroundShadow", "ps_6_0", null),
                ("OutlinePass.hlsl", "PSOutlineDepth", "ps_6_0", null),
            };

            foreach (var warm in warmTargets)
            {
                DxcCompilationResult hit = CompileTarget(compiler, includeSource, warm.File, warm.Entry, warm.Profile, warm.Defines);
                Assert.True(hit.CacheHit, $"Expected cache hit on repeat compile for {warm.File}:{warm.Entry}.");
                Assert.Equal("DXBC"u8.ToArray(), hit.Dxil[..4]);
            }

            Assert.Equal(coldInvocations, compiler.CompileInvocationCount);
        }
        finally
        {
            TryDeleteTemp(tempRoot);
        }
    }

    [Fact]
    public void CSharpAndHlslAbiConstantsMatchExactly()
    {
        var interopConsts = ParseHlslUintConstants(ModernV2ShaderLibrary.ReadEmbedded("ShaderInterop.hlsli"));
        var pbrConsts = ParseHlslUintConstants(ModernV2ShaderLibrary.ReadEmbedded("SurfacePbr.hlsli"));

        // 1. MaterialSurfaceClass (0..11) <-> SurfacePbr.hlsli MDA_SURFACE_CLASS_*
        var surfaceClassMap = new Dictionary<MaterialSurfaceClass, string>
        {
            [MaterialSurfaceClass.Default] = "MDA_SURFACE_CLASS_DEFAULT",
            [MaterialSurfaceClass.Face] = "MDA_SURFACE_CLASS_FACE",
            [MaterialSurfaceClass.Eye] = "MDA_SURFACE_CLASS_EYE",
            [MaterialSurfaceClass.Hair] = "MDA_SURFACE_CLASS_HAIR",
            [MaterialSurfaceClass.Skin] = "MDA_SURFACE_CLASS_SKIN",
            [MaterialSurfaceClass.Cloth] = "MDA_SURFACE_CLASS_CLOTH",
            [MaterialSurfaceClass.Leather] = "MDA_SURFACE_CLASS_LEATHER",
            [MaterialSurfaceClass.SilkSatin] = "MDA_SURFACE_CLASS_SILK_SATIN",
            [MaterialSurfaceClass.LaceSheer] = "MDA_SURFACE_CLASS_LACE_SHEER",
            [MaterialSurfaceClass.Metal] = "MDA_SURFACE_CLASS_METAL",
            [MaterialSurfaceClass.GemGlass] = "MDA_SURFACE_CLASS_GEM_GLASS",
            [MaterialSurfaceClass.Stage] = "MDA_SURFACE_CLASS_STAGE",
        };
        AssertEnumMatchesHlslPrefix(surfaceClassMap, pbrConsts, "MDA_SURFACE_CLASS_", static v => (uint)v);

        // 2. ModernV2SemanticRole (0..12) <-> ShaderInterop.hlsli MDA_ROLE_* (excluding MDA_ROLE_SKY_OVERRIDE)
        var roleMap = new Dictionary<ModernV2SemanticRole, string>
        {
            [ModernV2SemanticRole.Empty] = "MDA_ROLE_EMPTY",
            [ModernV2SemanticRole.Body] = "MDA_ROLE_BODY",
            [ModernV2SemanticRole.Face] = "MDA_ROLE_FACE",
            [ModernV2SemanticRole.Eye] = "MDA_ROLE_EYE",
            [ModernV2SemanticRole.Eyebrow] = "MDA_ROLE_EYEBROW",
            [ModernV2SemanticRole.Eyelash] = "MDA_ROLE_EYELASH",
            [ModernV2SemanticRole.Hair] = "MDA_ROLE_HAIR",
            [ModernV2SemanticRole.Skin] = "MDA_ROLE_SKIN",
            [ModernV2SemanticRole.Cloth] = "MDA_ROLE_CLOTH",
            [ModernV2SemanticRole.Metal] = "MDA_ROLE_METAL",
            [ModernV2SemanticRole.Stage] = "MDA_ROLE_STAGE",
            [ModernV2SemanticRole.Translucent] = "MDA_ROLE_TRANSLUCENT",
            [ModernV2SemanticRole.Outline] = "MDA_ROLE_OUTLINE",
        };
        AssertEnumMatchesHlslPrefix(roleMap, interopConsts, "MDA_ROLE_", static v => (uint)v, excludedHlslNames: ["MDA_ROLE_SKY_OVERRIDE"]);
        Assert.Equal(1u << 7, interopConsts["MDA_ROLE_SKY_OVERRIDE"]);
        foreach (ModernV2SemanticRole role in Enum.GetValues<ModernV2SemanticRole>())
            Assert.Equal(0u, (uint)role & interopConsts["MDA_ROLE_SKY_OVERRIDE"]);

        // MaterialSemanticRole (0..10) maps 1:1 to ModernV2SemanticRole (1..11) by +1 offset.
        foreach (MaterialSemanticRole coreRole in Enum.GetValues<MaterialSemanticRole>())
        {
            var mapped = Enum.Parse<ModernV2SemanticRole>(coreRole.ToString());
            Assert.Equal((byte)coreRole + 1, (byte)mapped);
        }

        // 3. ModernV2SemanticFlags (bit 0..7) <-> ShaderInterop.hlsli MDA_SEM_*
        var semanticFlagsMap = new Dictionary<ModernV2SemanticFlags, string>
        {
            [ModernV2SemanticFlags.IsCharacter] = "MDA_SEM_IS_CHARACTER",
            [ModernV2SemanticFlags.ShieldSsao] = "MDA_SEM_SHIELD_SSAO",
            [ModernV2SemanticFlags.AllowRimLight] = "MDA_SEM_ALLOW_RIM_LIGHT",
            [ModernV2SemanticFlags.AllowContactShadow] = "MDA_SEM_ALLOW_CONTACT_SHAD",
            [ModernV2SemanticFlags.IsOutline] = "MDA_SEM_IS_OUTLINE",
            [ModernV2SemanticFlags.IsTranslucent] = "MDA_SEM_IS_TRANSLUCENT",
            [ModernV2SemanticFlags.IsHair] = "MDA_SEM_IS_HAIR",
            [ModernV2SemanticFlags.IsFaceOrEye] = "MDA_SEM_IS_FACE_OR_EYE",
        };
        AssertFlagsEnumMatchesHlslPrefix(semanticFlagsMap, interopConsts, "MDA_SEM_", static v => (uint)v);

        // 4. ModernV2MaterialFlags (bit 0..23) <-> ShaderInterop.hlsli MDA_MAT_*
        var materialFlagsMap = new Dictionary<ModernV2MaterialFlags, string>
        {
            [ModernV2MaterialFlags.HasDiffuseTex] = "MDA_MAT_HAS_DIFFUSE_TEX",
            [ModernV2MaterialFlags.HasToonTex] = "MDA_MAT_HAS_TOON_TEX",
            [ModernV2MaterialFlags.SphereMultiply] = "MDA_MAT_SPHERE_MULTIPLY",
            [ModernV2MaterialFlags.SphereAdd] = "MDA_MAT_SPHERE_ADD",
            [ModernV2MaterialFlags.ReceiveSelfShadow] = "MDA_MAT_RECEIVE_SELF_SHADOW",
            [ModernV2MaterialFlags.CastSelfShadow] = "MDA_MAT_CAST_SELF_SHADOW",
            [ModernV2MaterialFlags.UseSceneLighting] = "MDA_MAT_USE_SCENE_LIGHTING",
            [ModernV2MaterialFlags.PhysicalStage] = "MDA_MAT_PHYSICAL_STAGE",
            [ModernV2MaterialFlags.HasSmoothNormalStream] = "MDA_MAT_HAS_SMOOTH_NORMAL",
            [ModernV2MaterialFlags.HasVertexColor] = "MDA_MAT_HAS_VERTEX_COLOR",
            [ModernV2MaterialFlags.IsAlphaTest] = "MDA_MAT_IS_ALPHA_TEST",
            [ModernV2MaterialFlags.IsTranslucent] = "MDA_MAT_IS_TRANSLUCENT",
            [ModernV2MaterialFlags.UsePmxToonRampTex] = "MDA_MAT_USE_PMX_TOON_RAMP",
            [ModernV2MaterialFlags.HasFaceSdfTex] = "MDA_MAT_HAS_FACE_SDF_TEX",
            [ModernV2MaterialFlags.HasTextureMorph] = "MDA_MAT_HAS_TEXTURE_MORPH",
            [ModernV2MaterialFlags.ExplicitOutlineColor] = "MDA_MAT_EXPLICIT_OUTLINE_COL",
            [ModernV2MaterialFlags.SubTextureMultiply] = "MDA_MAT_SUB_TEXTURE_MULTIPLY",
            [ModernV2MaterialFlags.SubTextureAdd] = "MDA_MAT_SUB_TEXTURE_ADD",
            [ModernV2MaterialFlags.PreserveGiPaletteBands] = "MDA_MAT_PRESERVE_GI_BANDS",
            [ModernV2MaterialFlags.ForceContinuousGi] = "MDA_MAT_FORCE_CONTINUOUS_GI",
            [ModernV2MaterialFlags.PreserveDirectLightPalette] = "MDA_MAT_PRESERVE_DIRECT_LIGHT_PALETTE",
            [ModernV2MaterialFlags.OutOfDomainPalette] = "MDA_MAT_OUT_OF_DOMAIN_PALETTE",
            [ModernV2MaterialFlags.UseSmoothNormalOutline] = "MDA_MAT_USE_SMOOTH_NORMAL_OUTLINE",
            [ModernV2MaterialFlags.SkyCharacter] = "MDA_MAT_SKY_CHARACTER",
            [ModernV2MaterialFlags.GeneratedCommonToon] = "MDA_MAT_GENERATED_COMMON_TOON",
            [ModernV2MaterialFlags.SingleSampleOutline] = "MDA_MAT_SINGLE_SAMPLE_OUTLINE",
        };
        AssertFlagsEnumMatchesHlslPrefix(materialFlagsMap, interopConsts, "MDA_MAT_", static v => (uint)v);

        // 5. ModernV2FrameFeatureFlags <-> ShaderInterop.hlsli MDA_FRAME_FLAG_* and MDA_GI_FLAG_*
        var frameFeatureMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(ModernV2FrameFeatureFlags.HasSkyEnv)] = "MDA_FRAME_FLAG_HAS_SKY_ENV",
            [nameof(ModernV2FrameFeatureFlags.AllowCharacterSky)] = "MDA_FRAME_FLAG_ALLOW_CHAR_SKY",
            [nameof(ModernV2FrameFeatureFlags.HasEnvFill)] = "MDA_FRAME_FLAG_HAS_ENV_FILL",
            [nameof(ModernV2FrameFeatureFlags.HasPhysicalStage)] = "MDA_FRAME_FLAG_HAS_PHYSICAL_STAGE",
            [nameof(ModernV2FrameFeatureFlags.GiEnabled)] = "MDA_GI_FLAG_ENABLED",
            [nameof(ModernV2FrameFeatureFlags.GiAdditive)] = "MDA_GI_FLAG_ADDITIVE",
            [nameof(ModernV2FrameFeatureFlags.GiPreserveBands)] = "MDA_GI_FLAG_PRESERVE_BANDS",
        };
        var frameFlagFields = typeof(ModernV2FrameFeatureFlags)
            .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(static f => f.IsLiteral && f.FieldType == typeof(uint))
            .ToArray();
        Assert.Equal(frameFeatureMap.Count, frameFlagFields.Length);

        var hlslFrameAndGiNames = interopConsts.Keys
            .Where(static k => k.StartsWith("MDA_FRAME_FLAG_", StringComparison.Ordinal) || k.StartsWith("MDA_GI_FLAG_", StringComparison.Ordinal))
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(frameFeatureMap.Values.OrderBy(static k => k, StringComparer.Ordinal).ToArray(), hlslFrameAndGiNames);

        foreach (FieldInfo field in frameFlagFields)
        {
            uint csValue = Assert.IsType<uint>(field.GetRawConstantValue());
            string hlslName = frameFeatureMap[field.Name];
            Assert.Equal(csValue, interopConsts[hlslName]);
        }

        // 6. ModernV2ToneMapperKind (0..3) <-> ShaderInterop.hlsli MDA_TONEMAP_*
        var toneMap = new Dictionary<ModernV2ToneMapperKind, string>
        {
            [ModernV2ToneMapperKind.None] = "MDA_TONEMAP_NONE",
            [ModernV2ToneMapperKind.GtUchimura] = "MDA_TONEMAP_GT_UCHIMURA",
            [ModernV2ToneMapperKind.PbrNeutral] = "MDA_TONEMAP_PBR_NEUTRAL",
            [ModernV2ToneMapperKind.AgX] = "MDA_TONEMAP_AGX",
        };
        AssertEnumMatchesHlslPrefix(toneMap, interopConsts, "MDA_TONEMAP_", static v => (uint)v);

        // 7. Sampler slots and invalid resource sentinel <-> ShaderInterop.hlsli MDA_SAMPLER_* / MDA_CMP_SAMPLER_*
        var samplerMap = new Dictionary<string, uint>(StringComparer.Ordinal)
        {
            ["MDA_SAMPLER_POINT_CLAMP"] = (uint)ModernV2SamplerSlot.PointClamp,
            ["MDA_SAMPLER_POINT_WRAP"] = (uint)ModernV2SamplerSlot.PointWrap,
            ["MDA_SAMPLER_LINEAR_CLAMP"] = (uint)ModernV2SamplerSlot.LinearClamp,
            ["MDA_SAMPLER_LINEAR_WRAP"] = (uint)ModernV2SamplerSlot.LinearWrap,
            ["MDA_SAMPLER_ANISO16_WRAP_BIAS0"] = (uint)ModernV2SamplerSlot.Aniso16WrapBias0,
            ["MDA_SAMPLER_ANISO16_CLAMP_BIAS0"] = (uint)ModernV2SamplerSlot.Aniso16ClampBias0,
            ["MDA_SAMPLER_ANISO16_WRAP_NEG"] = (uint)ModernV2SamplerSlot.Aniso16WrapNegBias,
            ["MDA_SAMPLER_ANISO16_CLAMP_NEG"] = (uint)ModernV2SamplerSlot.Aniso16ClampNegBias,
            ["MDA_SAMPLER_LINEAR_BORDER_WHITE"] = (uint)ModernV2SamplerSlot.LinearBorderWhite,
            ["MDA_SAMPLER_LINEAR_BORDER_BLACK"] = (uint)ModernV2SamplerSlot.LinearBorderBlack,
        };
        var hlslSamplerNames = interopConsts.Keys
            .Where(static k => k.StartsWith("MDA_SAMPLER_", StringComparison.Ordinal))
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(samplerMap.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray(), hlslSamplerNames);
        foreach (var (hlslName, expectedSlot) in samplerMap)
            Assert.Equal(expectedSlot, interopConsts[hlslName]);

        Assert.Equal((uint)ModernV2ComparisonSamplerSlot.ShadowLessEqual, interopConsts["MDA_CMP_SAMPLER_SHADOW_LE"]);
        Assert.Equal(uint.MaxValue, interopConsts["MDA_INVALID_RESOURCE"]);
    }

    [Fact]
    public void ConstantBufferStructLayoutsMatchHlslDeclarations()
    {
        string interopSource = StripHlslComments(ModernV2ShaderLibrary.ReadEmbedded("ShaderInterop.hlsli"));

        // Exact struct sizes & field-by-field layout parity against ShaderInterop.hlsli.
        AssertStructLayoutMatchesHlslBlock<ModernV2FrameConstants>(interopSource, "cbuffer FrameConstantsCB", expectedBytes: 1152);
        AssertStructLayoutMatchesHlslBlock<ModernV2DrawConstants>(interopSource, "struct DrawConstantsData", expectedBytes: 736);
        AssertStructLayoutMatchesHlslBlock<ModernV2PostConstants>(interopSource, "struct PostConstantsData", expectedBytes: 128);
        AssertStructLayoutMatchesHlslBlock<ModernV2NativeLightGpu>(interopSource, "struct NativeLightGpu", expectedBytes: 80);

        // Root constants: 16 scalar DWORDs (12 uint + 4 float = 64 bytes) match 4 vector slots (3 uint4 + 1 float4 = 64 bytes).
        var rootFields = ParseHlslBlockFields(interopSource, "cbuffer RootConstantsCB");
        Assert.Equal(4, rootFields.Count);
        Assert.Equal(64, rootFields.Sum(static f => HlslFieldByteSize(f.Type)));
        Assert.Equal(64, Marshal.SizeOf<ModernV2RootConstants>());
        Assert.Equal(16, typeof(ModernV2RootConstants).GetFields(BindingFlags.Public | BindingFlags.Instance).Length);

        // Optional vertex extra stream (SmoothNormal + OutlineWeight + VertexColor = 32 bytes).
        Assert.Equal(32, Marshal.SizeOf<ModernV2VertexExtra>());
        Assert.Equal(3, typeof(ModernV2VertexExtra).GetFields(BindingFlags.Public | BindingFlags.Instance).Length);

        // NativeLightGpu stride in LoadNativeLight must match Marshal.SizeOf<ModernV2NativeLightGpu>().
        Assert.Contains("uint offset = lightIndex * 80u;", interopSource, StringComparison.Ordinal);

        // Bindless sampler & UAV array capacities in ShaderInterop.hlsli must match ModernV2Bindless constants (zero StaticSamplers).
        Assert.Contains($"g_Samplers[{ModernV2Bindless.RegularSamplerCount}]", interopSource, StringComparison.Ordinal);
        Assert.Contains($"g_CmpSamplers[{ModernV2Bindless.ComparisonSamplerCount}]", interopSource, StringComparison.Ordinal);
        Assert.Contains($"g_RwTex2D[{ModernV2Bindless.UavTableSize}]", interopSource, StringComparison.Ordinal);
        Assert.Contains($"g_RwRawBuf[{ModernV2Bindless.UavTableSize}]", interopSource, StringComparison.Ordinal);
        Assert.DoesNotContain("StaticSampler", interopSource, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DirectionCFaceHairAndOutlineHardLineContractsHold()
    {
        string surfacePbr = StripHlslComments(ModernV2ShaderLibrary.ReadEmbedded("SurfacePbr.hlsli"));
        string basePass = StripHlslComments(ModernV2ShaderLibrary.ReadEmbedded("BasePass.hlsl"));
        string outlinePass = StripHlslComments(ModernV2ShaderLibrary.ReadEmbedded("OutlinePass.hlsl"));

        // 1. SurfacePbr.hlsli Face & Eye hard lines: immediate 0.0 exit and SphereAddResidualScale == 1.0.
        string evalSurfacePbrBody = ExtractHlslFunctionBody(surfacePbr, "MdaV2EvaluateSurfacePbr");
        Assert.Matches(
            @"if\s*\(\s*surfaceClass\s*==\s*MDA_SURFACE_CLASS_FACE\s*\|\|\s*surfaceClass\s*==\s*MDA_SURFACE_CLASS_EYE\s*\)\s*return\s+float3\s*\(\s*0\.0\s*,\s*0\.0\s*,\s*0\.0\s*\)\s*;",
            evalSurfacePbrBody);

        string sphereResidualBody = ExtractHlslFunctionBody(surfacePbr, "MdaV2ComputeSphereAddResidualScale");
        Assert.Matches(
            @"if\s*\(\s*surfaceClass\s*==\s*MDA_SURFACE_CLASS_FACE\s*\|\|\s*surfaceClass\s*==\s*MDA_SURFACE_CLASS_EYE\s*\)\s*return\s+1\.0\s*;",
            sphereResidualBody);

        // Cross-check C# Direction C surface inference hard lines even under aggressive PMX specular/shininess/sphere cues.
        var harshPmxFace = new SceneMaterial("Face", 0, 6, Vector4.One, Vector3.One, Vector3.Zero, 128f);
        var harshPmxEye = new SceneMaterial("Eye", 0, 6, Vector4.One, Vector3.One, Vector3.Zero, 128f);
        var harshPmxSkin = new SceneMaterial("Skin", 0, 6, Vector4.One, Vector3.One, Vector3.Zero, 128f);

        foreach (var (mat, role, expectedClass) in new[]
        {
            (harshPmxFace, MaterialSemanticRole.Face, MaterialSurfaceClass.Face),
            (harshPmxEye, MaterialSemanticRole.Eye, MaterialSurfaceClass.Eye),
        })
        {
            var props = MaterialSemanticClassifier.InferSurfaceProperties(mat, role, hasAddSphereMap: true, hasMultiplySphereMap: false);
            Assert.Equal(expectedClass, props.SurfaceClass);
            Assert.Equal(0f, props.Metallic);
            Assert.Equal(0f, props.SpecularIblWeight);
            Assert.Equal(0f, props.Anisotropy);
            Assert.Equal(0f, props.ClearCoat);
            Assert.Equal(0f, props.SphereAddToIblBlend);
        }

        var skinProps = MaterialSemanticClassifier.InferSurfaceProperties(harshPmxSkin, MaterialSemanticRole.Skin, hasAddSphereMap: true);
        Assert.Equal(MaterialSurfaceClass.Skin, skinProps.SurfaceClass);
        Assert.Equal(0f, skinProps.Metallic);
        Assert.Equal(0f, skinProps.Anisotropy);
        Assert.Equal(0f, skinProps.ClearCoat);
        Assert.True(skinProps.Roughness >= 0.76f, $"Skin roughness must stay matte (>=0.76), got {skinProps.Roughness}.");
        Assert.True(skinProps.SpecularIblWeight <= 0.03f, $"Skin specular IBL weight must stay restrained (<=0.03), got {skinProps.SpecularIblWeight}.");

        // 2. BasePass.hlsl Face/Eye cel lighting, 3D PCSM exemption, hair-on-face isolation, hair angel ring, and eye-over-hair stencil pass.
        string builtInSurfaceBody = ExtractHlslFunctionBody(basePass, "EvaluateBuiltInModernV2Surface");
        Assert.Contains("hairOnFaceVis = isFace ? MdaV2SampleHairOnFaceShadow(", builtInSurfaceBody, StringComparison.Ordinal);
        Assert.Contains("MdaV2EvaluateFaceSdfLighting(", builtInSurfaceBody, StringComparison.Ordinal);
        Assert.Contains("MdaV2BlendFaceSphereNormal(", builtInSurfaceBody, StringComparison.Ordinal);
        Assert.Contains("MdaV2EvaluateAnimeFaceCel(", builtInSurfaceBody, StringComparison.Ordinal);
        Assert.Matches(@"float\s+hueShiftScale\s*=\s*\(\s*isFace\s*\|\|\s*isEye\s*\)\s*\?\s*0\.0\s*:", builtInSurfaceBody);
        Assert.Matches(@"bool\s+facial\s*=\s*isFace\s*\|\|\s*isEye\s*\|\|\s*surfaceClass\s*==\s*MDA_SURFACE_CLASS_FACE\s*\|\|\s*surfaceClass\s*==\s*MDA_SURFACE_CLASS_EYE\s*;", builtInSurfaceBody);
        Assert.Contains("if (!facial && (isHair || surfaceClass == MDA_SURFACE_CLASS_HAIR))", builtInSurfaceBody, StringComparison.Ordinal);
        Assert.Contains("MdaV2EvaluateDirectionCHairAngelRing(", builtInSurfaceBody, StringComparison.Ordinal);
        Assert.Contains("MdaV2EvaluateHairStrandIbl(", builtInSurfaceBody, StringComparison.Ordinal);
        Assert.Contains("else if (!facial)", builtInSurfaceBody, StringComparison.Ordinal);
        Assert.Contains("MdaV2EvaluateSurfacePbr(", builtInSurfaceBody, StringComparison.Ordinal);

        // Verify Face/Eye shadow branch sets shadowVis = 1.0 when !hasFaceSdf and never calls MdaV2SampleCharacterShadow inside the Face/Eye block.
        int faceShadowBranchStart = builtInSurfaceBody.IndexOf("if (isFace || isEye)", StringComparison.Ordinal);
        int elseShadowBranchStart = builtInSurfaceBody.IndexOf("else if (receiveSelfShadow)", faceShadowBranchStart, StringComparison.Ordinal);
        Assert.True(faceShadowBranchStart >= 0 && elseShadowBranchStart > faceShadowBranchStart);
        string faceShadowBlock = builtInSurfaceBody[faceShadowBranchStart..elseShadowBranchStart];
        Assert.Contains("shadowVis = 1.0;", faceShadowBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("MdaV2SampleCharacterShadow", faceShadowBlock, StringComparison.Ordinal);

        // Verify PSEyeOverHair depth-delta gate, SSAO shield, contact-shadow removal, and >= 0.75 reactive floor.
        string eyeOverHairBody = ExtractHlslFunctionBody(basePass, "PSEyeOverHair");
        Assert.Contains("abs(eyeViewZ - hairViewZ) > 2.5", eyeOverHairBody, StringComparison.Ordinal);
        Assert.Contains("~MDA_SEM_ALLOW_CONTACT_SHAD", eyeOverHairBody, StringComparison.Ordinal);
        Assert.Contains("MDA_SEM_SHIELD_SSAO | MDA_SEM_IS_FACE_OR_EYE", eyeOverHairBody, StringComparison.Ordinal);
        Assert.Contains("max(o.SemanticMask.b, 0.75)", eyeOverHairBody, StringComparison.Ordinal);

        // 3. OutlinePass.hlsl lightweight pass invariant & restrained fine-line markers.
        Assert.DoesNotContain("EvaluateBuiltInModernV2Surface", outlinePass, StringComparison.Ordinal);
        string vsOutlineBody = ExtractHlslFunctionBody(outlinePass, "VSOutline");
        Assert.Contains("closeDamp * farTaper", vsOutlineBody, StringComparison.Ordinal);
        Assert.Contains("#ifdef MDA_STANDARD_Z", vsOutlineBody, StringComparison.Ordinal);

        string psOutlineBody = ExtractHlslFunctionBody(outlinePass, "PSOutline");
        Assert.Contains("MDA_ROLE_OUTLINE", psOutlineBody, StringComparison.Ordinal);
        Assert.Contains("MDA_SEM_SHIELD_SSAO | MDA_SEM_IS_OUTLINE", psOutlineBody, StringComparison.Ordinal);
        Assert.Contains("0.90", psOutlineBody, StringComparison.Ordinal);
    }

    private static DxcCompilationResult CompileTarget(
        DxcShaderCompiler compiler,
        IDxcIncludeSource includeSource,
        string fileName,
        string entryPoint,
        string profile,
        IReadOnlyDictionary<string, string?>? defines)
    {
        string source = ModernV2ShaderLibrary.ReadEmbedded(fileName);
        string virtualName = $"ModernV2/{fileName}";
        if (profile.StartsWith("vs_", StringComparison.Ordinal))
            return compiler.CompileVertex(source, entryPoint, profile, includeSource, defines, virtualName);
        if (profile.StartsWith("cs_", StringComparison.Ordinal))
            return compiler.CompileCompute(source, entryPoint, profile, includeSource, defines, virtualName);
        return compiler.CompilePixel(source, entryPoint, profile, includeSource, defines, virtualName);
    }

    private static (DxcShaderCompiler Compiler, string TempRoot) CreateIsolatedDxcCompiler()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "mda-v2-static-contract-dxc-" + Guid.NewGuid().ToString("N")[..8]);
        return (new DxcShaderCompiler(DxcShaderCompiler.ResolveCompilerPath(), tempRoot), tempRoot);
    }

    private static void TryDeleteTemp(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static Dictionary<string, uint> ParseHlslUintConstants(string hlslSource)
    {
        string clean = StripHlslComments(hlslSource);
        var result = new Dictionary<string, uint>(StringComparer.Ordinal);
        var matches = Regex.Matches(
            clean,
            @"static\s+const\s+uint\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<expr>[^;]+);",
            RegexOptions.CultureInvariant);

        foreach (Match match in matches)
        {
            string name = match.Groups["name"].Value;
            string expr = match.Groups["expr"].Value.Trim();
            uint value = EvaluateUintConstExpression(expr);
            Assert.True(result.TryAdd(name, value), $"Duplicate HLSL constant '{name}'.");
        }

        return result;
    }

    private static uint EvaluateUintConstExpression(string expr)
    {
        var shiftMatch = Regex.Match(expr, @"^(?<lhs>0x[0-9A-Fa-f]+|\d+)[uU]?\s*<<\s*(?<rhs>\d+)[uU]?$", RegexOptions.CultureInvariant);
        if (shiftMatch.Success)
        {
            uint lhs = ParseUintLiteral(shiftMatch.Groups["lhs"].Value);
            int shift = int.Parse(shiftMatch.Groups["rhs"].Value, CultureInfo.InvariantCulture);
            return lhs << shift;
        }

        var literalMatch = Regex.Match(expr, @"^(?<val>0x[0-9A-Fa-f]+|\d+)[uU]?$", RegexOptions.CultureInvariant);
        if (literalMatch.Success)
            return ParseUintLiteral(literalMatch.Groups["val"].Value);

        throw new InvalidOperationException($"Unsupported HLSL uint constant expression: '{expr}'.");
    }

    private static uint ParseUintLiteral(string literal)
        => literal.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.Parse(literal[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : uint.Parse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture);

    private static void AssertEnumMatchesHlslPrefix<TEnum>(
        IReadOnlyDictionary<TEnum, string> mapping,
        IReadOnlyDictionary<string, uint> hlslConstants,
        string hlslPrefix,
        Func<TEnum, uint> toUint,
        string[]? excludedHlslNames = null)
        where TEnum : struct, Enum
    {
        var allEnumValues = Enum.GetValues<TEnum>();
        Assert.Equal(allEnumValues.Length, mapping.Count);

        var excluded = new HashSet<string>(excludedHlslNames ?? [], StringComparer.Ordinal);
        var hlslNames = hlslConstants.Keys
            .Where(k => k.StartsWith(hlslPrefix, StringComparison.Ordinal) && !excluded.Contains(k))
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToArray();
        var mappedNames = mapping.Values.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(mappedNames, hlslNames);

        foreach (TEnum value in allEnumValues)
        {
            string hlslName = mapping[value];
            Assert.True(hlslConstants.TryGetValue(hlslName, out uint hlslValue), $"Missing HLSL constant '{hlslName}'.");
            Assert.Equal(toUint(value), hlslValue);
        }
    }

    private static void AssertFlagsEnumMatchesHlslPrefix<TEnum>(
        IReadOnlyDictionary<TEnum, string> mapping,
        IReadOnlyDictionary<string, uint> hlslConstants,
        string hlslPrefix,
        Func<TEnum, uint> toUint)
        where TEnum : struct, Enum
    {
        var nonZeroValues = Enum.GetValues<TEnum>().Where(v => toUint(v) != 0u).ToArray();
        Assert.Equal(nonZeroValues.Length, mapping.Count);

        var hlslNames = hlslConstants.Keys
            .Where(k => k.StartsWith(hlslPrefix, StringComparison.Ordinal))
            .OrderBy(static k => k, StringComparer.Ordinal)
            .ToArray();
        var mappedNames = mapping.Values.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(mappedNames, hlslNames);

        foreach (TEnum value in nonZeroValues)
        {
            string hlslName = mapping[value];
            Assert.True(hlslConstants.TryGetValue(hlslName, out uint hlslValue), $"Missing HLSL flag constant '{hlslName}'.");
            Assert.Equal(toUint(value), hlslValue);
        }
    }

    private static void AssertStructLayoutMatchesHlslBlock<TStruct>(string cleanHlsl, string blockHeader, int expectedBytes)
        where TStruct : struct
    {
        var hlslFields = ParseHlslBlockFields(cleanHlsl, blockHeader);
        var csFields = typeof(TStruct).GetFields(BindingFlags.Public | BindingFlags.Instance);

        Assert.Equal(hlslFields.Count, csFields.Length);

        int hlslBytes = 0;
        for (int i = 0; i < hlslFields.Count; i++)
        {
            var (hlslType, hlslName) = hlslFields[i];
            FieldInfo csField = csFields[i];

            int fieldBytes = HlslFieldByteSize(hlslType);
            Type expectedCsType = hlslType switch
            {
                "row_major float4x4" => typeof(Matrix4x4),
                "float4" => typeof(Vector4),
                "uint4" => typeof(UInt4),
                _ => throw new InvalidOperationException($"Unexpected HLSL field type '{hlslType}' in '{blockHeader}'."),
            };

            Assert.True(
                csField.FieldType == expectedCsType,
                $"Type mismatch at {blockHeader}[{i}] ({hlslName} vs {csField.Name}): HLSL={hlslType}, C#={csField.FieldType.Name}.");
            Assert.Equal(hlslBytes, Marshal.OffsetOf<TStruct>(csField.Name).ToInt32());
            hlslBytes += fieldBytes;
        }

        Assert.Equal(expectedBytes, hlslBytes);
        Assert.Equal(expectedBytes, Marshal.SizeOf<TStruct>());
        Assert.Equal(0, Marshal.SizeOf<TStruct>() % 16);
    }

    private static List<(string Type, string Name)> ParseHlslBlockFields(string cleanHlsl, string blockHeader)
    {
        int headerIndex = cleanHlsl.IndexOf(blockHeader, StringComparison.Ordinal);
        Assert.True(headerIndex >= 0, $"Could not locate HLSL declaration '{blockHeader}'.");

        int openBrace = cleanHlsl.IndexOf('{', headerIndex);
        Assert.True(openBrace >= 0, $"Missing '{{' for HLSL declaration '{blockHeader}'.");

        int closeBrace = FindMatchingCloseBrace(cleanHlsl, openBrace);
        string body = cleanHlsl[(openBrace + 1)..closeBrace];

        var fields = new List<(string Type, string Name)>();
        var matches = Regex.Matches(
            body,
            @"(?<type>(?:row_major\s+)?[A-Za-z_][A-Za-z0-9_]*)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*;",
            RegexOptions.CultureInvariant);

        foreach (Match match in matches)
        {
            string normalizedType = Regex.Replace(match.Groups["type"].Value.Trim(), @"\s+", " ");
            fields.Add((normalizedType, match.Groups["name"].Value));
        }

        return fields;
    }

    private static int HlslFieldByteSize(string hlslType) => hlslType switch
    {
        "row_major float4x4" => 64,
        "float4" or "uint4" => 16,
        _ => throw new InvalidOperationException($"Unsupported HLSL constant buffer field type '{hlslType}'."),
    };

    private static string ExtractHlslFunctionBody(string cleanHlsl, string functionName)
    {
        var matches = Regex.Matches(
            cleanHlsl,
            $@"\b{Regex.Escape(functionName)}\s*\(",
            RegexOptions.CultureInvariant);

        foreach (Match match in matches)
        {
            int openParen = match.Index + match.Length - 1;
            int parenDepth = 0;
            int i = openParen;
            for (; i < cleanHlsl.Length; i++)
            {
                if (cleanHlsl[i] == '(')
                    parenDepth++;
                else if (cleanHlsl[i] == ')' && --parenDepth == 0)
                    break;
            }

            if (parenDepth != 0)
                continue;

            int j = i + 1;
            while (j < cleanHlsl.Length && char.IsWhiteSpace(cleanHlsl[j]))
                j++;

            // Skip optional HLSL return semantic such as ": SV_Target0".
            if (j < cleanHlsl.Length && cleanHlsl[j] == ':')
            {
                j++;
                while (j < cleanHlsl.Length && cleanHlsl[j] != '{' && cleanHlsl[j] != ';')
                    j++;
            }

            if (j < cleanHlsl.Length && cleanHlsl[j] == '{')
            {
                int closeBrace = FindMatchingCloseBrace(cleanHlsl, j);
                return cleanHlsl[(j + 1)..closeBrace];
            }
        }

        throw new InvalidOperationException($"Could not locate HLSL function definition '{functionName}'.");
    }

    private static int FindMatchingCloseBrace(string text, int openBraceIndex)
    {
        int depth = 0;
        for (int i = openBraceIndex; i < text.Length; i++)
        {
            if (text[i] == '{')
                depth++;
            else if (text[i] == '}' && --depth == 0)
                return i;
        }

        throw new InvalidOperationException("Unbalanced braces in HLSL source.");
    }

    private static string StripHlslComments(string source)
    {
        string noBlock = Regex.Replace(source, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline | RegexOptions.CultureInvariant);
        return Regex.Replace(noBlock, @"//[^\r\n]*", string.Empty, RegexOptions.CultureInvariant);
    }
}
