// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"

// Modern V2 GroundShadow Pass:
// Projects CastGroundShadow materials onto y = 0 along g_RootF0.xyz (ProjectionDirection.y < 0).
// Uses ModernV2StencilBits.GroundShadowBit (0x01) when stencil is enabled to prevent overlap double-blending,
// and blends/outputs linearized ground color from g_Draw.BaseColor.

cbuffer DrawCB : register(b2, space0)
{
    DrawConstantsData g_Draw;
};

struct VSIn
{
    float3 Position : POSITION;
    float3 Normal   : NORMAL;
    float2 Uv       : TEXCOORD0;
};

struct VSOut
{
    float4 Position : SV_POSITION;
};

VSOut VSGroundShadow(VSIn input)
{
    VSOut o;
    float3 dir = g_RootF0.xyz;
    float invY = (abs(dir.y) > 1e-5) ? (1.0 / dir.y) : -1.0;
    float3 localProj = float3(
        input.Position.x - input.Position.y * dir.x * invY,
        0.0,
        input.Position.z - input.Position.y * dir.z * invY);
    float4 worldPos = mul(float4(localProj, 1.0), g_Draw.World);
    float4 clipPos = mul(worldPos, g_ViewProjection);
    // Tiny Reverse-Z depth bias avoids z-fighting on y = 0 stage floors while staying behind foreground feet/legs.
    clipPos.z += 1e-5 * clipPos.w;
    o.Position = clipPos;
    return o;
}

float4 PSGroundShadow(VSOut input) : SV_Target0
{
    float4 c = g_Draw.BaseColor;
    float a = saturate(c.a);
    float3 rgb = SanitizeHdr(c.rgb);
    if (g_RootU0.x != 0u)
        rgb *= a;
    return float4(rgb, a);
}
