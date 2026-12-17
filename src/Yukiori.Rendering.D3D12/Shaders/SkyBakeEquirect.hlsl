// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer SkyBakeConstants : register(b0) {
    float4 FaceAndSize;
    float4 PrimaryLightDir;
    float4 PrimaryLightColor;
};
Texture2D<float4> EquirectTex : register(t0);
SamplerState LinearWrap : register(s0);
static const float SKY_PI = 3.14159265359;
float4 PSBakeEquirect(float4 pos : SV_Position, float2 texcoord : TEXCOORD0) : SV_Target {
    float3 d = CubeFaceDirection((int)FaceAndSize.x, texcoord);
    float phi = atan2(d.z, d.x);
    float u = phi * (0.5 / SKY_PI) + 0.5;
    float v = acos(clamp(d.y, -1.0, 1.0)) / SKY_PI;
    float3 col = max(EquirectTex.SampleLevel(LinearWrap, float2(u, v), 0).rgb, 0.0);
    return float4(col, 1.0);
}