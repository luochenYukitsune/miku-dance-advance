// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#ifndef MDA_MODERN_V2_SHADER_INTEROP_HLSLI
#define MDA_MODERN_V2_SHADER_INTEROP_HLSLI

// Shared Modern V2 C#/HLSL interop contract.
// ZERO string .Replace() or Regex patching: all passes compile via DXC SM6.0+ with virtual IDxcIncludeHandler.

static const uint MDA_ROLE_EMPTY       = 0u;
static const uint MDA_ROLE_BODY        = 1u;
static const uint MDA_ROLE_FACE        = 2u;
static const uint MDA_ROLE_EYE         = 3u;
static const uint MDA_ROLE_EYEBROW     = 4u;
static const uint MDA_ROLE_EYELASH     = 5u;
static const uint MDA_ROLE_HAIR        = 6u;
static const uint MDA_ROLE_SKIN        = 7u;
static const uint MDA_ROLE_CLOTH       = 8u;
static const uint MDA_ROLE_METAL       = 9u;
static const uint MDA_ROLE_STAGE       = 10u;
static const uint MDA_ROLE_TRANSLUCENT = 11u;
static const uint MDA_ROLE_OUTLINE     = 12u;

static const uint MDA_SEM_IS_CHARACTER        = 1u << 0;
static const uint MDA_SEM_SHIELD_SSAO         = 1u << 1;
static const uint MDA_SEM_ALLOW_RIM_LIGHT     = 1u << 2;
static const uint MDA_SEM_ALLOW_CONTACT_SHAD  = 1u << 3;
static const uint MDA_SEM_IS_OUTLINE          = 1u << 4;
static const uint MDA_SEM_IS_TRANSLUCENT      = 1u << 5;
static const uint MDA_SEM_IS_HAIR             = 1u << 6;
static const uint MDA_SEM_IS_FACE_OR_EYE      = 1u << 7;

static const uint MDA_MAT_HAS_DIFFUSE_TEX     = 1u << 0;
static const uint MDA_MAT_HAS_TOON_TEX        = 1u << 1;
static const uint MDA_MAT_SPHERE_MULTIPLY     = 1u << 2;
static const uint MDA_MAT_SPHERE_ADD          = 1u << 3;
static const uint MDA_MAT_RECEIVE_SELF_SHADOW = 1u << 4;
static const uint MDA_MAT_CAST_SELF_SHADOW    = 1u << 5;
static const uint MDA_MAT_USE_SCENE_LIGHTING  = 1u << 6;
static const uint MDA_MAT_PHYSICAL_STAGE      = 1u << 7;
static const uint MDA_MAT_HAS_SMOOTH_NORMAL   = 1u << 8;
static const uint MDA_MAT_HAS_VERTEX_COLOR    = 1u << 9;
static const uint MDA_MAT_IS_ALPHA_TEST       = 1u << 10;
static const uint MDA_MAT_IS_TRANSLUCENT      = 1u << 11;
static const uint MDA_MAT_USE_PMX_TOON_RAMP    = 1u << 12;
static const uint MDA_MAT_HAS_FACE_SDF_TEX     = 1u << 13;
static const uint MDA_MAT_HAS_TEXTURE_MORPH    = 1u << 14;
static const uint MDA_MAT_EXPLICIT_OUTLINE_COL = 1u << 15;
static const uint MDA_MAT_SUB_TEXTURE_MULTIPLY = 1u << 16;
static const uint MDA_MAT_SUB_TEXTURE_ADD      = 1u << 17;
static const uint MDA_MAT_PRESERVE_GI_BANDS    = 1u << 18;
static const uint MDA_MAT_FORCE_CONTINUOUS_GI  = 1u << 19;
static const uint MDA_MAT_PRESERVE_DIRECT_LIGHT_PALETTE = 1u << 20;
static const uint MDA_MAT_OUT_OF_DOMAIN_PALETTE = 1u << 21;
static const uint MDA_MAT_USE_SMOOTH_NORMAL_OUTLINE = 1u << 22;
static const uint MDA_MAT_SKY_CHARACTER         = 1u << 23;
static const uint MDA_MAT_GENERATED_COMMON_TOON = 1u << 24;
static const uint MDA_MAT_SINGLE_SAMPLE_OUTLINE = 1u << 25;

bool MdaV2SkyCharacter(uint materialFlags)
{
    return (materialFlags & MDA_MAT_SKY_CHARACTER) != 0u;
}

static const uint MDA_FRAME_FLAG_HAS_SKY_ENV        = 1u << 0;
static const uint MDA_FRAME_FLAG_ALLOW_CHAR_SKY     = 1u << 1;
static const uint MDA_FRAME_FLAG_HAS_ENV_FILL       = 1u << 2;
static const uint MDA_FRAME_FLAG_HAS_PHYSICAL_STAGE = 1u << 3;

static const uint MDA_GI_FLAG_ENABLED        = 1u << 0;
static const uint MDA_GI_FLAG_ADDITIVE       = 1u << 1;
static const uint MDA_GI_FLAG_PRESERVE_BANDS = 1u << 2;

static const uint MDA_SAMPLER_POINT_CLAMP         = 0u;
static const uint MDA_SAMPLER_POINT_WRAP          = 1u;
static const uint MDA_SAMPLER_LINEAR_CLAMP        = 2u;
static const uint MDA_SAMPLER_LINEAR_WRAP         = 3u;
static const uint MDA_SAMPLER_ANISO16_WRAP_BIAS0  = 4u;
static const uint MDA_SAMPLER_ANISO16_CLAMP_BIAS0 = 5u;
static const uint MDA_SAMPLER_ANISO16_WRAP_NEG    = 6u;
static const uint MDA_SAMPLER_ANISO16_CLAMP_NEG   = 7u;
static const uint MDA_SAMPLER_LINEAR_BORDER_WHITE = 12u;
static const uint MDA_SAMPLER_LINEAR_BORDER_BLACK = 13u;

static const uint MDA_CMP_SAMPLER_SHADOW_LE       = 0u;

static const uint MDA_TONEMAP_NONE        = 0u;
static const uint MDA_TONEMAP_GT_UCHIMURA = 1u;
static const uint MDA_TONEMAP_PBR_NEUTRAL = 2u;
static const uint MDA_TONEMAP_AGX         = 3u;

static const uint MDA_INVALID_RESOURCE = 0xFFFFFFFFu;

cbuffer RootConstantsCB : register(b0, space0)
{
    uint4  g_RootU0;
    uint4  g_RootU1;
    uint4  g_RootU2;
    float4 g_RootF0;
};

cbuffer FrameConstantsCB : register(b1, space0)
{
    row_major float4x4 g_ViewProjection;
    row_major float4x4 g_InvViewProjection;
    row_major float4x4 g_PrevViewProjection;
    row_major float4x4 g_View;
    row_major float4x4 g_Projection;
    row_major float4x4 g_SphereRotation;

    float4 g_CameraEyeAndOrtho;          // xyz = eye, w = 1 if ortho
    float4 g_CameraForwardAndNear;       // xyz = forward, w = near
    float4 g_CameraUpAndFar;             // xyz = up, w = far
    float4 g_ViewportMetrics;            // width, height, 1/width, 1/height
    float4 g_JitterParams;               // jitterX, jitterY, prevJitterX, prevJitterY

    float4 g_PrimaryLightDirAndStrength; // xyz = toward light, w = strength
    float4 g_PrimaryLightColorAndFloor;  // rgb = linear light color, w = dark scene ambient floor
    float4 g_AmbientTintAndStrength;     // rgb = chromatic sky/GI ambient tint, w = tint strength
    float4 g_SkyGroundAndIntensity;      // rgb = ground bounce tint, w = sky intensity

    row_major float4x4 g_PcsmLightViewProj;
    float4 g_PcsmMetrics;                // 1/w, 1/h, zRange, active

    row_major float4x4 g_CsmLightViewProj0;
    row_major float4x4 g_CsmLightViewProj1;
    row_major float4x4 g_CsmLightViewProj2;
    float4 g_CsmSplitDepths;             // split0, split1, split2, cascadeCount
    float4 g_CsmTexelSizes;              // 1/w0, 1/w1, 1/w2, active
    float4 g_PcsmWorldMetrics;           // texelWorldX, texelWorldY, depthRange, active
    float4 g_CsmWorldTexelSizes;         // texelWorld0, texelWorld1, texelWorld2, active
    float4 g_CsmDepthRanges;             // depthRange0, depthRange1, depthRange2, 0

    float4 g_ShadowTuning;               // pcsmSoftness, csmSoftness, normalOffsetBias, hairShadowThickness
    float4 g_ShadowTuning2;              // hairShadowOffsetPixels, hairShadowStrength, contactShadowStrength, contactShadowRadius
    float4 g_LightingFeedback;           // ambientConvergence, terminatorWidth, shadowHueShift, hairSpecStrength
    float4 g_LightingFeedback2;          // rimStrength, toonMultiLightBanding, multiLightClamp, eyeOverHairOpacity
    float4 g_AmbientClampParams;         // maxBrightness, maxSaturation, rimEdge, rayGiStrength
    float4 g_ToneMapParams;              // exposureMultiplier, toneMapMode, contrast, saturation
    float4 g_ToneMapTints;               // shadowTintScale, highlightTintScale, straightAlpha, pad
    float4 g_OutlineGlobal;              // baseWidth, minClipW, maxClipW, distanceScale

    uint4  g_GlobalTexIndices;           // x=whiteTex, y=flatNormalTex, z=skyIrradianceCube, w=skyRadianceCube
    uint4  g_ShadowTexIndices;           // x=pcsmTex, y=csmTex0, z=csmTex1, w=csmTex2
    uint4  g_AuxResourceIndices;         // x=hairDepthTex, y=rayGiTex, z=nativeLightsBuf, w=nativeLightCount
    uint4  g_FrameFeatureFlags;          // x=sky:1, character sky:2, env fill:4, physical stage:8, y=GI flags, z=hasHairDepth, w=bit0:hasVertexExtras | bit1:useWorldSpaceSphereMap
    uint4  g_NativeShadowMeta;           // x=nativeShadowAtlasSrv, y=nativeShadowMatricesBufSrv, z=atlasColumns, w=atlasRows
    float4 g_PbrIblParams;               // x=prefilterMaxMip, y=charSpecularIblStrength, z=hasPrefilterCube (0/1), w=surface response
    uint4  g_PbrResourceIndices;         // x=skyPrefilterCubeSrv, y=0, z=0, w=0
    float4 g_CharacterAmbient;           // rgb = permitted upper hemisphere, w = permitted environment intensity
    float4 g_SkyTintAndRotation;         // rgb = linear sky tint, w = sky rotation radians
};

struct DrawConstantsData
{
    row_major float4x4 World;
    row_major float4x4 PrevWorld;
    row_major float4x4 NormalWorld;

    float4 BaseColor;
    float4 AmbientAndConvergence;
    float4 SpecularAndPower;
    float4 EmissionAndCutoff;
    float4 ToonShadowColorAndSharp;
    float4 RimColorAndWeight;
    float4 OutlineColorAndWidth;
    float4 OutlineParams;             // x = outlineAlpha [0..1], y/z/w = 0

    float4 FaceBasisForward;
    float4 FaceBasisRight;
    float4 FaceCenterWorld;

    float4 ToonUvTransform;
    float4 DiffuseMulFactor;
    float4 DiffuseAddFactor;
    float4 SphereMulFactor;
    float4 SphereAddFactor;
    float4 ToonMulFactor;
    float4 ToonAddFactor;

    uint4  TexIndices0;       // x=diffuseTex, y=toonTex, z=sphereTex, w=faceSdfTex
    uint4  TexIndices1;       // x=normalTex, y=maskTex, z=diffuseSampler, w=toonSampler
    uint4  MaterialMeta;      // x=semanticRole, y=semanticFlags, z=materialFlags, w=materialIndex
    float4 ReactiveAndPolicy; // x=reactiveWeight, y=aoWeight, z=stageLightResponse, w=isDoubleSided
    uint4  PluginTexIndices0; // Bindless plugin Texture2D slots 0..3 (MDA_INVALID_RESOURCE if unbound)
    uint4  PluginTexIndices1; // Bindless plugin Texture2D slots 4..7 (MDA_INVALID_RESOURCE if unbound)
    uint4  PluginBufferMeta;    // x=pluginRawBufSrv, y=pluginBufBytes, z=pluginTexCount, w=pluginFeatureFlags
    uint4  LightReceiverMeta;   // x=receiverMask, y=autoCharLightMask, z=ambientFeedbackScaleBits, w=additionalUvBufSrv
    uint4  PluginBufferIndices; // Bindless ByteAddressBuffer SRVs for plugin buffer slots 0..3 (MDA_INVALID_RESOURCE if unbound)
    uint4  PluginGeometryMeta;  // x=rawRadialSeedsBufSrv, y=materialStartIndex, z=geometryInputFlags, w=0
    float4 StylizedLightParams; // x=castShadowStrength [0..1], y=faceLightStrength [0..1], z=hasStylizedLightControl (0/1), w=0
    float4 StylizedFaceLightDir;// xyz=normalized face light direction, w=hasDir (0/1)
    uint4  TranslucentRemapMeta;// x=primIdMapBufSrv (MDA_INVALID_RESOURCE if none), y=runTriangleBase, z=0, w=0
    float4 SurfacePbrParams0;   // x=metallic, y=roughness, z=specularIblWeight, w=anisotropy
    float4 SurfacePbrParams1;   // x=sheen, y=clearCoat, z=translucency, w=sphereAddToIblBlend
    uint4  SurfacePbrMeta;      // x=surfaceClassId (0..11 matching MaterialSurfaceClass), y=0, z=0, w=0
};

struct PostConstantsData
{
    float4 Metrics;
    float4 Params0;
    float4 Params1;
    float4 Params2;
    float4 Color0;
    float4 Color1;
    uint4  TexIndices0;
    uint4  TexIndices1;
};

struct NativeLightGpu
{
    float4 PositionAndKind;
    float4 DirectionAndRange;
    float4 ColorAndIntensity;
    float4 ConeAndFlags;
    float4 ShadowMeta;
};

// Dynamic sampler heaps (ZERO StaticSamplerDescription)
SamplerState           g_Samplers[32]    : register(s0, space0);
SamplerComparisonState g_CmpSamplers[4]  : register(s0, space1);

// Tier 2+ / SM6.0 Simulated Bindless unbounded descriptor tables
Texture2D<float4>   g_Tex2D[]     : register(t0, space1);
TextureCube<float4> g_TexCube[]   : register(t0, space2);
ByteAddressBuffer   g_RawBuf[]    : register(t0, space3);
Texture2D<float>    g_Tex2DF[]    : register(t0, space4);
Texture2D<uint>     g_Tex2DU[]    : register(t0, space5);
Texture2D<float2>   g_Tex2DF2[]   : register(t0, space6);
Texture2DMS<float4> g_Tex2DMs[]   : register(t0, space7);
Texture2DMS<float>  g_Tex2DMsF[]  : register(t0, space8);

// Bounded UAV tables for compute passes
RWTexture2D<float4> g_RwTex2D[8]  : register(u0, space0);
RWByteAddressBuffer g_RwRawBuf[8] : register(u0, space1);

// Bindless helpers with NonUniformResourceIndex safety
float4 SampleBindless2D(uint texIdx, uint samplerIdx, float2 uv)
{
    return g_Tex2D[NonUniformResourceIndex(texIdx)].Sample(g_Samplers[NonUniformResourceIndex(samplerIdx)], uv);
}

float4 SampleBindless2DLevel(uint texIdx, uint samplerIdx, float2 uv, float lod)
{
    return g_Tex2D[NonUniformResourceIndex(texIdx)].SampleLevel(g_Samplers[NonUniformResourceIndex(samplerIdx)], uv, lod);
}

float4 LoadBindless2D(uint texIdx, int2 coord)
{
    return g_Tex2D[NonUniformResourceIndex(texIdx)].Load(int3(coord, 0));
}

float LoadBindlessDepth(uint texIdx, int2 coord)
{
    return g_Tex2DF[NonUniformResourceIndex(texIdx)].Load(int3(coord, 0));
}

float4 LoadBindless2DMs(uint texIdx, int2 coord, int sampleIndex)
{
    return g_Tex2DMs[NonUniformResourceIndex(texIdx)].Load(coord, sampleIndex);
}

float LoadBindlessDepthMs(uint texIdx, int2 coord, int sampleIndex)
{
    return g_Tex2DMsF[NonUniformResourceIndex(texIdx)].Load(coord, sampleIndex);
}

float SampleBindlessDepthLevel(uint texIdx, uint samplerIdx, float2 uv, float lod)
{
    return g_Tex2DF[NonUniformResourceIndex(texIdx)].SampleLevel(g_Samplers[NonUniformResourceIndex(samplerIdx)], uv, lod);
}

float SampleBindlessShadowCmp(uint texIdx, float2 uv, float compareDepth)
{
    return g_Tex2DF[NonUniformResourceIndex(texIdx)].SampleCmpLevelZero(
        g_CmpSamplers[MDA_CMP_SAMPLER_SHADOW_LE], uv, compareDepth);
}

float4 SampleBindlessCubeLevel(uint cubeIdx, uint samplerIdx, float3 dir, float lod)
{
    return g_TexCube[NonUniformResourceIndex(cubeIdx)].SampleLevel(g_Samplers[NonUniformResourceIndex(samplerIdx)], dir, lod);
}

NativeLightGpu LoadNativeLight(uint bufIdx, uint lightIndex)
{
    uint offset = lightIndex * 80u;
    NativeLightGpu l;
    l.PositionAndKind   = asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(offset + 0u));
    l.DirectionAndRange = asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(offset + 16u));
    l.ColorAndIntensity = asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(offset + 32u));
    l.ConeAndFlags      = asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(offset + 48u));
    l.ShadowMeta        = asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(offset + 64u));
    return l;
}

float4x4 LoadBindlessMatrix4x4(uint bufIdx, uint matrixIndex)
{
    uint offset = matrixIndex * 64u;
    float4 r0 = asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(offset + 0u));
    float4 r1 = asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(offset + 16u));
    float4 r2 = asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(offset + 32u));
    float4 r3 = asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(offset + 48u));
    return float4x4(r0, r1, r2, r3);
}

// Preserve the semantic role and its eight flags. Reserve the high role bit only
// for pixels whose host sky assignment differs from the semantic character bit.
static const uint MDA_ROLE_SKY_OVERRIDE = 1u << 7;

float4 EncodeSemanticMask(uint role, uint flags, float reactive, float aoWeight)
{
    return float4(role / 255.0, flags / 255.0, saturate(reactive), saturate(aoWeight));
}

float4 EncodeSemanticMask(uint role, uint flags, float reactive, float aoWeight, uint materialFlags)
{
    if ((g_FrameFeatureFlags.x & MDA_FRAME_FLAG_HAS_SKY_ENV) != 0u &&
        MdaV2SkyCharacter(materialFlags) != ((flags & MDA_SEM_IS_CHARACTER) != 0u))
        role |= MDA_ROLE_SKY_OVERRIDE;
    return EncodeSemanticMask(role, flags, reactive, aoWeight);
}

bool MdaV2PixelSkyCharacter(float4 encoded, uint flags)
{
    bool overrideRole = ((uint)round(encoded.r * 255.0) & MDA_ROLE_SKY_OVERRIDE) != 0u;
    return ((flags & MDA_SEM_IS_CHARACTER) != 0u) != overrideRole;
}

void DecodeSemanticMask(float4 encoded, out uint role, out uint flags, out float reactive, out float aoWeight)
{
    role = (uint)round(encoded.r * 255.0) & ~MDA_ROLE_SKY_OVERRIDE;
    flags = (uint)round(encoded.g * 255.0);
    reactive = encoded.b;
    aoWeight = encoded.a;
}

#endif
