// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer SpatialConstants : register(b0) { uint Width; uint Height; uint SampleIndex; uint Samples; };
StructuredBuffer<float4> Accumulation : register(t0);
float4 VSResolve(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
float4 PSResolve(float4 position : SV_Position) : SV_Target {
    // Root SRVs have no descriptor bounds. Clamp helper lanes even if FXC flattens branches.
    uint2 pixel = min(uint2(position.xy), uint2(Width - 1, Height - 1));
    return Accumulation[pixel.y * Width + pixel.x];
}