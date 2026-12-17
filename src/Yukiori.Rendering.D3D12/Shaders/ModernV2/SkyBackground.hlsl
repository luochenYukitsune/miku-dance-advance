// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"

// M2 Linear FP16 HDR Sky Background pass (runs first into linear HDR main RT).

cbuffer PostCB : register(b2, space0)
{
    PostConstantsData g_Post;
};

// g_Post.Params0: x = rotationRadians, y = intensity, z = isOrtho, w = pad
// g_Post.Color0:  rgb = tint, a = backgroundAlpha
// g_Post.TexIndices0.x = skyRadianceCubeIdx

float4 PSSkyBackground(FullscreenVSOut input) : SV_Target0
{
    float2 ndc = float2(input.Uv.x * 2.0 - 1.0, 1.0 - input.Uv.y * 2.0);
    float3 dir;
    if (g_Post.Params0.z > 0.5)
    {
        float4 nearW = mul(float4(ndc, 1.0, 1.0), g_InvViewProjection);
        float4 farW  = mul(float4(ndc, 0.0, 1.0), g_InvViewProjection);
        dir = SafeNormalize(farW.xyz / max(abs(farW.w), 1e-6) - nearW.xyz / max(abs(nearW.w), 1e-6), float3(0.0, 0.0, 1.0));
    }
    else
    {
        float4 farW = mul(float4(ndc, 0.0, 1.0), g_InvViewProjection);
        float3 worldPoint = farW.xyz / max(abs(farW.w), 1e-6);
        dir = SafeNormalize(worldPoint - g_CameraEyeAndOrtho.xyz, float3(0.0, 0.0, 1.0));
    }

    float angle = g_Post.Params0.x;
    float c = cos(angle);
    float s = sin(angle);
    float3 rotDir = float3(dir.x * c - dir.z * s, dir.y, dir.x * s + dir.z * c);

    float3 radiance = SampleBindlessCubeLevel(g_Post.TexIndices0.x, MDA_SAMPLER_LINEAR_CLAMP, rotDir, 0.0).rgb;
    float3 hdr = SanitizeHdr(radiance * g_Post.Color0.rgb * g_Post.Params0.y);
    return float4(hdr, g_Post.Color0.a);
}
