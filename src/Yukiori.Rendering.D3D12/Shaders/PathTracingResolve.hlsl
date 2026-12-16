// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer ResolveConstants : register(b0) {
    uint4 Dimensions; // x=width, y=height, z=shadingMode(0=ToonHybrid,1=Physical,2=mixed), w=straightAlpha
};
StructuredBuffer<float4> FinalRadiance : register(t0);
StructuredBuffer<float4> GuidePosDepth : register(t1);

float4 VSResolve(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
}

float3 PtSrgbToLinearExact(float3 srgb) {
    float3 c = saturate(srgb);
    float3 low = c / 12.92;
    float3 high = pow((c + 0.055) / 1.055, 2.4);
    return float3(c.x <= 0.04045 ? low.x : high.x, c.y <= 0.04045 ? low.y : high.y, c.z <= 0.04045 ? low.z : high.z);
}

struct ResolveOutput {
    float4 Color : SV_Target;
    float Depth : SV_Depth;
};

ResolveOutput PSResolve(float4 pos : SV_Position) {
    uint2 p = min((uint2)pos.xy, Dimensions.xy - 1u);
    uint idx = p.y * Dimensions.x + p.x;
    float4 col = FinalRadiance[idx];
    if (!all(isfinite(col))) col = float4(0, 0, 0, 1);
    float alpha = saturate(col.a);
    float3 rgb = max(col.rgb, 0.0);
    // Output un-tonemapped linear HDR R16G16B16A16_Float into V2's PostToneMap pipeline:
    // ToonHybrid traces in display sRGB so convert unpremultiplied color to linear before PostToneMap(None) OETF;
    // Physical & PhysicalWithStyledCharacters already accumulate un-tonemapped linear HDR.
    if (Dimensions.z == 0u) {
        if (Dimensions.w != 0u) {
            float3 unpremul = alpha > 1e-4 ? (rgb / alpha) : float3(0, 0, 0);
            rgb = PtSrgbToLinearExact(unpremul) * alpha;
        } else {
            rgb = PtSrgbToLinearExact(rgb);
        }
    }
    ResolveOutput o;
    o.Color = float4(rgb, alpha);
    // Reverse-Z depth (1.0 = Near, 0.0 = Far) for V2 styled/outline overlay compositing.
    o.Depth = 1.0 - saturate(GuidePosDepth[idx].w);
    return o;
}
