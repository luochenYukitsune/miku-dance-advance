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
TextureCube<float4> RadianceCube : register(t0);
SamplerState LinearClamp : register(s0);
static const float SKY_PI = 3.14159265359;
float4 PSBakeIrradiance(float4 pos : SV_Position, float2 texcoord : TEXCOORD0) : SV_Target {
    float3 N = CubeFaceDirection((int)FaceAndSize.x, texcoord);
    float3 up = abs(N.y) < 0.999 ? float3(0.0, 1.0, 0.0) : float3(0.0, 0.0, 1.0);
    float3 right = normalize(cross(up, N));
    up = cross(N, right);
    float3 irr = 0.0;
    const uint kSamples = 64u;
    [loop] for (uint i = 0u; i < kSamples; i++) {
        float u1 = ((float)i + 0.5) / (float)kSamples;
        float u2 = frac((float)i * 0.61803398875);
        float phi = 2.0 * SKY_PI * u2;
        float cosTheta = sqrt(saturate(1.0 - u1));
        float sinTheta = sqrt(saturate(u1));
        float3 localDir = float3(cos(phi) * sinTheta, sin(phi) * sinTheta, cosTheta);
        float3 sampleDir = normalize(right * localDir.x + up * localDir.y + N * localDir.z);
        irr += max(RadianceCube.SampleLevel(LinearClamp, sampleDir, 0).rgb, 0.0);
    }
    return float4(irr / (float)kSamples, 1.0);
}