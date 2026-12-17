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
static const float SKY_MAX_SPECULAR_RADIANCE = 32.0;
static const float SKY_PI = 3.14159265359;

float3 SampleMirrorFootprint(float2 pixel, float3 direction) {
    float sourceSize = FaceAndSize.w;
    float scale = sourceSize / FaceAndSize.y;
    // A single linear tap already integrates an aligned 2x2 footprint.
    if (scale <= 1.0 || scale == 2.0)
        return RadianceCube.SampleLevel(LinearClamp, direction, 0).rgb;

    // Pair adjacent texels into one bilinear tap. At fractional edges the two
    // weights are their covered lengths, so partial texels keep their energy.
    float2 lower = floor(pixel) * scale;
    float2 upper = lower + scale;
    float3 sum = 0.0;
    [loop] for (float y = floor(lower.y); y < upper.y; y += 2.0) {
        [loop] for (float x = floor(lower.x); x < upper.x; x += 2.0) {
            float2 first = float2(x, y);
            float2 coverage = min(first + 2.0, upper) - max(first, lower);
            float2 second = saturate(upper - first - 1.0);
            float2 uv = (first + 0.5 + second / coverage) / sourceSize;
            float3 dir = CubeFaceDirection((int)FaceAndSize.x, uv);
            sum += RadianceCube.SampleLevel(LinearClamp, dir, 0).rgb * (coverage.x * coverage.y);
        }
    }
    return sum / (scale * scale);
}

float4 PSBakePrefilter(float4 pos : SV_Position, float2 texcoord : TEXCOORD0) : SV_Target {
    float3 N = CubeFaceDirection((int)FaceAndSize.x, texcoord);
    float3 V = N;
    float roughness = FaceAndSize.z;
    if (roughness == 0.0) {
        return float4(clamp(SampleMirrorFootprint(pos.xy, N), 0.0, SKY_MAX_SPECULAR_RADIANCE), 1.0);
    }
    float3 up = abs(N.y) < 0.999 ? float3(0.0, 1.0, 0.0) : float3(0.0, 0.0, 1.0);
    float3 right = normalize(cross(up, N));
    up = cross(N, right);
    float a = roughness * roughness;
    float a2 = a * a;
    float3 prefilteredColor = 0.0;
    float totalWeight = 0.0;
    const uint kSamples = 64u;
    [loop] for (uint i = 0u; i < kSamples; i++) {
        float u1 = ((float)i + 0.5) / (float)kSamples;
        float u2 = frac((float)i * 0.61803398875);
        float phi = 2.0 * SKY_PI * u2;
        float cosTheta = sqrt(saturate((1.0 - u1) / (1.0 + (a2 - 1.0) * u1)));
        float sinTheta = sqrt(saturate(1.0 - cosTheta * cosTheta));
        float3 H_local = float3(cos(phi) * sinTheta, sin(phi) * sinTheta, cosTheta);
        float3 H = normalize(right * H_local.x + up * H_local.y + N * H_local.z);
        float3 L = normalize(2.0 * dot(V, H) * H - V);
        float ndotl = dot(N, L);
        if (ndotl > 0.0) {
            float3 sampleColor = clamp(RadianceCube.SampleLevel(LinearClamp, L, 0).rgb, 0.0, SKY_MAX_SPECULAR_RADIANCE);
            prefilteredColor += sampleColor * ndotl;
            totalWeight += ndotl;
        }
    }
    return float4(prefilteredColor / max(totalWeight, 1e-4), 1.0);
}
