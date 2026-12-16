// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer SkyBackgroundConstants : register(b0) {
    row_major float4x4 InvViewProj;
    float4 TintAndIntensity;
    float4 RotationAndOrtho;
};
TextureCube<float4> RadianceCube : register(t0);
SamplerState LinearClamp : register(s0);

float3 LinearToSrgb(float3 c) {
    c = saturate(c);
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(max(c, 0.0031308), 1.0 / 2.4) - 0.055;
    return lerp(lo, hi, step(0.0031308, c));
}

float4 PSSkyBackground(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
    float2 ndc = float2(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
    float4 nearClip = mul(float4(ndc, 0.0, 1.0), InvViewProj);
    float4 farClip = mul(float4(ndc, 1.0, 1.0), InvViewProj);
    float3 nearW = nearClip.xyz / nearClip.w;
    float3 farW = farClip.xyz / farClip.w;
    float3 dir = normalize(farW - nearW);
    float s = sin(RotationAndOrtho.x), c = cos(RotationAndOrtho.x);
    float3 rotDir = float3(dir.x * c - dir.z * s, dir.y, dir.x * s + dir.z * c);
    float3 rad = max(RadianceCube.SampleLevel(LinearClamp, rotDir, 0).rgb, 0.0) * TintAndIntensity.rgb * TintAndIntensity.w;
    return float4(LinearToSrgb(rad), 1.0);
}