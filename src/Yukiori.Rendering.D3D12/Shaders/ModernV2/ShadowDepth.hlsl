// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"
#include "MaterialCommon.hlsli"

// M3 Shadow Depth & Hair Depth Pre-Pass shader with Alpha Cutout support.
// Used for:
// - Per-Character Shadow Map (PCSM)
// - Scene CSM cascades (2-3)
// - Screen-Space Hair Depth Pre-Pass (Hair materials only)
// - Native additional light shadow atlas (projectionMode == 5u)
// RootConstants g_RootU0.x selects projection mode:
//   0 = PCSM (g_PcsmLightViewProj)
//   1 = CSM Cascade 0
//   2 = CSM Cascade 1
//   3 = CSM Cascade 2
//   4 = Camera ViewProjection (Hair Depth Pre-Pass)
//   5 = Native Light Shadow Atlas

cbuffer DrawCB : register(b2, space0)
{
    DrawConstantsData g_Draw;
};

struct VSIn
{
    float3 Position : POSITION;
    float3 Normal   : NORMAL;
    float2 Uv       : TEXCOORD0;
#ifdef MDA_V2_HAS_VERTEX_EXTRAS
    float3 SmoothNormal  : NORMAL1;
    float  OutlineWeight : TEXCOORD1;
    float4 VertexColor   : COLOR0;
#endif
};

struct VSOut
{
    float4 Position     : SV_POSITION;
    float2 Uv           : TEXCOORD0;
    float2 AdditionalUv : TEXCOORD1;
    float3 WorldNormal  : TEXCOORD2;
    float4 VertexColor  : COLOR0;
};

float4x4 SelectProjection(uint mode)
{
    if (mode == 0u) return g_PcsmLightViewProj;
    if (mode == 1u) return g_CsmLightViewProj0;
    if (mode == 2u) return g_CsmLightViewProj1;
    if (mode == 3u) return g_CsmLightViewProj2;
    if (mode == 5u && g_NativeShadowMeta.y != MDA_INVALID_RESOURCE)
        return LoadBindlessMatrix4x4(g_NativeShadowMeta.y, g_RootU0.y);
    return g_ViewProjection;
}

VSOut VSDepth(VSIn input, uint vertexId : SV_VertexID)
{
    VSOut o;
    float4 worldPos = mul(float4(input.Position, 1.0), g_Draw.World);
    o.Position = mul(worldPos, SelectProjection(g_RootU0.x));
    o.Uv = input.Uv;
    o.AdditionalUv = input.Uv;
    if (g_Draw.LightReceiverMeta.w != MDA_INVALID_RESOURCE)
        o.AdditionalUv = asfloat(g_RawBuf[NonUniformResourceIndex(g_Draw.LightReceiverMeta.w)].Load2(vertexId * 64u));

    float3 worldN = mul(float4(input.Normal, 0.0), g_Draw.NormalWorld).xyz;
    o.WorldNormal = dot(worldN, worldN) > 1e-12 ? normalize(worldN) : float3(0.0, 1.0, 0.0);
#ifdef MDA_V2_HAS_VERTEX_EXTRAS
    o.VertexColor = input.VertexColor;
#else
    o.VertexColor = float4(1.0, 1.0, 1.0, 1.0);
#endif
    return o;
}

void PSDepthCutout(VSOut input)
{
    float alpha = MdaV2SampleCutoutAlpha(g_Draw, input.Uv, input.AdditionalUv, input.VertexColor);
    MdaV2ClipGeometricCoverage(g_Draw, alpha, input.WorldNormal);
}
