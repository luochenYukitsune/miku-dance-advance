// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer FsrConstants : register(b0) { float4 Extents; float4 Sharpness; };
Texture2D<float4> InputTexture : register(t0);
SamplerState LinearClamp : register(s0);
static float4 gRcasCenter;
AF4 FsrEasuRF(AF2 p) { return InputTexture.GatherRed(LinearClamp, p); }
AF4 FsrEasuGF(AF2 p) { return InputTexture.GatherGreen(LinearClamp, p); }
AF4 FsrEasuBF(AF2 p) { return InputTexture.GatherBlue(LinearClamp, p); }
AF4 FsrRcasLoadF(ASU2 p) {
    // Texture.Load does not obey sampler addressing. Clamp all five taps, including one-pixel axes.
    float4 s = InputTexture.Load(int3(clamp(p, int2(0, 0), max(int2(Extents.zw) - 1, int2(0, 0))), 0));
    if (Sharpness.y > 0.5) {
        float centerAlpha = max(gRcasCenter.a, 1e-4);
        float3 centerStraight = gRcasCenter.rgb / centerAlpha;
        float3 tapStraight = s.a > 1e-4 ? (s.rgb / s.a) : centerStraight;
        s.rgb = lerp(centerStraight, tapStraight, saturate(s.a)) * gRcasCenter.a;
    }
    return s;
}
void FsrRcasInputF(inout AF1 r, inout AF1 g, inout AF1 b) {}
float4 VSMain(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
float4 PSEasu(float4 position : SV_Position) : SV_Target {
    uint4 c0, c1, c2, c3;
    FsrEasuCon(c0, c1, c2, c3, Extents.x, Extents.y, Extents.x, Extents.y, Extents.z, Extents.w);
    float3 color; FsrEasuF(color, uint2(position.xy), c0, c1, c2, c3);
    if (Sharpness.y > 0.5) {
        float2 uv = position.xy / max(Extents.zw, float2(1.0, 1.0));
        float alpha = saturate(InputTexture.SampleLevel(LinearClamp, uv, 0).a);
        if (alpha <= 0.0)
            return float4(0, 0, 0, 0);
        return float4(saturate(color), alpha);
    }
    return float4(color, 1);
}
float4 PSRcas(float4 position : SV_Position) : SV_Target {
    if (Sharpness.y > 0.5) {
        int2 maxCoord = max(int2(Extents.zw) - 1, int2(0, 0));
        int2 coord = clamp(int2(position.xy), int2(0, 0), maxCoord);
        gRcasCenter = InputTexture.Load(int3(coord, 0));
        if (gRcasCenter.a <= 0.0)
            return float4(0, 0, 0, 0);
    } else {
        gRcasCenter = float4(0, 0, 0, 1);
    }
    uint4 con; FsrRcasCon(con, Sharpness.x);
    float3 color; FsrRcasF(color.r, color.g, color.b, uint2(position.xy), con);
    return Sharpness.y > 0.5 ? float4(saturate(color), saturate(gRcasCenter.a)) : float4(color, 1);
}