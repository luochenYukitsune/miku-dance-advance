// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#ifndef MDA_MODERN_V2_SURFACE_CONTRACT_HLSLI
#define MDA_MODERN_V2_SURFACE_CONTRACT_HLSLI

#include "ShaderInterop.hlsli"

// V2 Surface & Outline plugin shader ABI contract.
// Built-in Modern V2 passes and V2 Style Plugins share these exact structs via #include "ModernV2/SurfaceContract.hlsli".

struct MdaV2SurfaceInput
{
    float3 WorldPosition;
    float3 WorldNormal;
    float3 SmoothNormal;
    float3 ViewDir;
    float2 Uv;
    float2 AdditionalUv;
    float2 ScreenUv;
    float4 VertexColor;
    float  ClipW;
    bool   IsFrontFace;
    uint   SemanticRole;
    uint   SemanticFlags;
    uint   MaterialFlags;
    float3 ModelPosition;
    float3 ModelNormal;
    float4 Uv1;
    float4 Uv2;
    float4 Uv3;
    float4 Uv4;
    float3 RawRadialSeed;
    uint   PrimitiveId;
};

struct MdaV2SurfaceOutput
{
    float3 ColorLinear;
    float  Alpha;
    float3 ShadingNormal;
    float  Roughness;
    float  ReactiveMask;
    float  AoWeight;
    uint   SemanticRole;
    uint   SemanticFlags;
};

struct MdaV2OutlineInput
{
    float3 WorldPosition;
    float3 WorldNormal;
    float2 Uv;
    float4 VertexColor;
    uint   SemanticRole;
};

MdaV2SurfaceOutput MdaV2CreateDefaultSurfaceOutput(MdaV2SurfaceInput input)
{
    MdaV2SurfaceOutput o;
    o.ColorLinear = float3(0.0, 0.0, 0.0);
    o.Alpha = 1.0;
    o.ShadingNormal = dot(input.WorldNormal, input.WorldNormal) > 1e-12 ? normalize(input.WorldNormal) : float3(0.0, 1.0, 0.0);
    o.Roughness = 0.7;
    o.ReactiveMask = 0.0;
    o.AoWeight = 1.0;
    o.SemanticRole = input.SemanticRole;
    o.SemanticFlags = input.SemanticFlags;
    return o;
}

// Helper for V2 Style Plugins to read their custom per-material ByteAddressBuffer constant payload (16-byte aligned).
float4 MdaV2LoadPluginFloat4(DrawConstantsData drawData, uint byteOffset)
{
    if (drawData.PluginBufferMeta.x == MDA_INVALID_RESOURCE || byteOffset + 16u > drawData.PluginBufferMeta.y)
        return float4(0.0, 0.0, 0.0, 0.0);
    return asfloat(g_RawBuf[NonUniformResourceIndex(drawData.PluginBufferMeta.x)].Load4(byteOffset));
}

// Helper for V2 Style Plugins to sample their bound Texture2D slot [0..7] with optional fallback color.
float4 MdaV2SamplePluginTex2D(DrawConstantsData drawData, uint slotIndex, uint samplerIdx, float2 uv, float4 fallbackColor)
{
    uint texIdx = MDA_INVALID_RESOURCE;
    if (slotIndex == 0u) texIdx = drawData.PluginTexIndices0.x;
    else if (slotIndex == 1u) texIdx = drawData.PluginTexIndices0.y;
    else if (slotIndex == 2u) texIdx = drawData.PluginTexIndices0.z;
    else if (slotIndex == 3u) texIdx = drawData.PluginTexIndices0.w;
    else if (slotIndex == 4u) texIdx = drawData.PluginTexIndices1.x;
    else if (slotIndex == 5u) texIdx = drawData.PluginTexIndices1.y;
    else if (slotIndex == 6u) texIdx = drawData.PluginTexIndices1.z;
    else if (slotIndex == 7u) texIdx = drawData.PluginTexIndices1.w;

    if (texIdx == MDA_INVALID_RESOURCE)
        return fallbackColor;
    return SampleBindless2D(texIdx, samplerIdx, uv);
}

// Returns the bindless ByteAddressBuffer SRV index bound to plugin buffer slot [0..3], or MDA_INVALID_RESOURCE.
uint MdaV2GetPluginBufferSrv(DrawConstantsData drawData, uint slotIndex)
{
    if (slotIndex == 0u) return drawData.PluginBufferIndices.x;
    if (slotIndex == 1u) return drawData.PluginBufferIndices.y;
    if (slotIndex == 2u) return drawData.PluginBufferIndices.z;
    if (slotIndex == 3u) return drawData.PluginBufferIndices.w;
    return MDA_INVALID_RESOURCE;
}

// Loads a 16-byte float4 from a bound plugin structured/raw buffer slot [0..3] at byteOffset.
float4 MdaV2LoadPluginBufferFloat4(DrawConstantsData drawData, uint slotIndex, uint byteOffset)
{
    uint bufIdx = MdaV2GetPluginBufferSrv(drawData, slotIndex);
    if (bufIdx == MDA_INVALID_RESOURCE)
        return float4(0.0, 0.0, 0.0, 0.0);
    return asfloat(g_RawBuf[NonUniformResourceIndex(bufIdx)].Load4(byteOffset));
}

// Loads one 64-byte D3D12TangentCorner record from a bound MikkTangentCorners plugin buffer slot.
void MdaV2LoadMikkTangentCorner(
    DrawConstantsData drawData,
    uint slotIndex,
    uint cornerIndex,
    out float4 worldPos,
    out float4 worldNormal,
    out float4 tangent,
    out float4 uvParity)
{
    uint bufIdx = MdaV2GetPluginBufferSrv(drawData, slotIndex);
    if (bufIdx == MDA_INVALID_RESOURCE)
    {
        worldPos = float4(0.0, 0.0, 0.0, 1.0);
        worldNormal = float4(0.0, 1.0, 0.0, 0.0);
        tangent = float4(1.0, 0.0, 0.0, 1.0);
        uvParity = float4(0.0, 0.0, 1.0, 0.0);
        return;
    }
    uint baseByte = cornerIndex * 64u;
    ByteAddressBuffer buf = g_RawBuf[NonUniformResourceIndex(bufIdx)];
    worldPos    = asfloat(buf.Load4(baseByte + 0u));
    worldNormal = asfloat(buf.Load4(baseByte + 16u));
    tangent     = asfloat(buf.Load4(baseByte + 32u));
    uvParity    = asfloat(buf.Load4(baseByte + 48u));
}

// Evaluates barycentrically interpolated MikkTSpace world tangent (.xyz) + handedness sign (.w)
// from a bound MikkTangentCorners buffer slot, falling back to (1,0,0,1) if unbound.
float4 MdaV2EvaluateMikkTangent(MdaV2SurfaceInput input, DrawConstantsData drawData, uint slotIndex = 0u)
{
    uint bufIdx = MdaV2GetPluginBufferSrv(drawData, slotIndex);
    if (bufIdx == MDA_INVALID_RESOURCE)
        return float4(1.0, 0.0, 0.0, 1.0);

    uint cBase = input.PrimitiveId * 3u;
    float4 p0, n0, t0, uvp0;
    float4 p1, n1, t1, uvp1;
    float4 p2, n2, t2, uvp2;
    MdaV2LoadMikkTangentCorner(drawData, slotIndex, cBase + 0u, p0, n0, t0, uvp0);
    MdaV2LoadMikkTangentCorner(drawData, slotIndex, cBase + 1u, p1, n1, t1, uvp1);
    MdaV2LoadMikkTangentCorner(drawData, slotIndex, cBase + 2u, p2, n2, t2, uvp2);

    float3 v0 = p1.xyz - p0.xyz;
    float3 v1 = p2.xyz - p0.xyz;
    float3 v2 = input.WorldPosition - p0.xyz;
    float d00 = dot(v0, v0);
    float d01 = dot(v0, v1);
    float d11 = dot(v1, v1);
    float d20 = dot(v2, v0);
    float d21 = dot(v2, v1);
    float denom = d00 * d11 - d01 * d01;
    float3 b = float3(1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0);
    if (abs(denom) > 1e-12)
    {
        float w1 = (d11 * d20 - d01 * d21) / denom;
        float w2 = (d00 * d21 - d01 * d20) / denom;
        float w0 = 1.0 - w1 - w2;
        b = saturate(float3(w0, w1, w2));
        float bSum = max(b.x + b.y + b.z, 1e-6);
        b /= bSum;
    }

    float3 tInterp = t0.xyz * b.x + t1.xyz * b.y + t2.xyz * b.z;
    float tLenSq = dot(tInterp, tInterp);
    float3 tNorm = tLenSq > 1e-12 ? tInterp * rsqrt(tLenSq) : float3(1.0, 0.0, 0.0);
    float signW = (t0.w >= 0.0) ? 1.0 : -1.0;
    return float4(tNorm, signW);
}

#endif
