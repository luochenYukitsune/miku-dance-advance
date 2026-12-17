// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer RcasConstants : register(b0) { float4 Params; };
Texture2D<float4> InputTexture : register(t0);
static float4 gRcasCenter;
AF4 FsrRcasLoadF(ASU2 p) {
    int2 maxCoord = max(int2(Params.xy) - 1, int2(0, 0));
    float4 s = InputTexture.Load(int3(clamp(p, int2(0, 0), maxCoord), 0));
    if (Params.w > 0.5)
        s.rgb = lerp(gRcasCenter.rgb, s.rgb, s.a);
    return s;
}
void FsrRcasInputF(inout AF1 r, inout AF1 g, inout AF1 b) {}
float4 VSMain(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
float4 PSRcasStandalone(float4 position : SV_Position) : SV_Target {
    int2 maxCoord = max(int2(Params.xy) - 1, int2(0, 0));
    uint2 coord = uint2(position.xy);
    gRcasCenter = InputTexture.Load(int3(clamp(int2(coord), int2(0, 0), maxCoord), 0));
    if (Params.w > 0.5 && gRcasCenter.a <= 0.0)
        return float4(0, 0, 0, 0);
    uint4 con;
    FsrRcasCon(con, Params.z);
    float3 color;
    FsrRcasF(color.r, color.g, color.b, coord, con);
    return float4(saturate(color), gRcasCenter.a);
}