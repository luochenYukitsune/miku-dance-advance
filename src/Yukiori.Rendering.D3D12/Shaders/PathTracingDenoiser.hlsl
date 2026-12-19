// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer DenoiseConstants : register(b0) {
    uint4 Dimensions; // x=width, y=height, z=accumulatedFrames, w=mode(1=Spatial,2=TemporalSpatial) | (4=straightAlpha)
    float4 Weights;   // x=mixed stage sample count (zero for other modes), y=normalPower, z=depthThreshold, w=albedoSigma
};
StructuredBuffer<float4> InputColor : register(t0);
StructuredBuffer<float4> GuidePosDepth : register(t1);
StructuredBuffer<float4> GuideNormalMat : register(t2);
StructuredBuffer<float4> GuideAlbedo : register(t3);
RWStructuredBuffer<float4> OutputColor : register(u0);

float KernelWeight(int offset, float spacing) {
    float distance = (float)abs(offset);
    float a = distance / spacing;
    // Fractional radii fade the last tap to zero instead of extrapolating
    // the kernel to negative weights beyond its support.
    float coverage = saturate(2.0 * spacing + 1.0 - distance);
    return coverage * (a < 1.0 ? lerp(1.0, 2.0 / 3.0, a) : lerp(2.0 / 3.0, 1.0 / 6.0, saturate(a - 1.0)));
}

[numthreads(8, 8, 1)]
void CSDenoise(uint3 thread : SV_DispatchThreadID) {
    if (any(thread.xy >= Dimensions.xy)) return;
    uint idx = thread.y * Dimensions.x + thread.x;
    float4 center = InputColor[idx];
    float4 nMat0 = GuideNormalMat[idx];
    bool straightAlpha = (Dimensions.w & 4u) != 0u;
    uint mode = Dimensions.w & 3u;
    if (nMat0.w < 0.5 || !all(isfinite(center)) || (straightAlpha && center.a <= 1e-4)) {
        OutputColor[idx] = center;
        return;
    }

    float3 p0 = GuidePosDepth[idx].xyz;
    float3 n0 = normalize(nMat0.xyz);
    float3 a0 = GuideAlbedo[idx].rgb;
    float mat0 = nMat0.w;

    // In TemporalSpatial mode, progressively relax spatial smoothing as accumulatedFrames converges.
    float temporalRelax = mode == 2u ? rsqrt(max((float)Dimensions.z, 1.0)) : 1.0;
    float filterStrength = saturate(temporalRelax);
    // A single path is a poor edge detector: using its luminance as the
    // reference rejects every dark neighbour of a bright indirect hit.
    // At low sample counts rely on stable centre-ray geometry and albedo.
    float uncertainty = Weights.x > 0.0 ? rsqrt(Weights.x) : 0.0;
    if (filterStrength < 0.05) {
        OutputColor[idx] = center;
        return;
    }

    float3 centerRgb = straightAlpha ? (center.rgb / center.a) : center.rgb;
    float3 sumRgb = centerRgb;
    float sumWeight = 1.0;
    float centerLum = dot(centerRgb, float3(0.2126, 0.7152, 0.0722));

    // Dilate the existing spline footprint continuously as confidence falls.
    float spacing = 1.0 + uncertainty;
    int radius = (int)ceil(2.0 * spacing);
    [loop] for (int dy = -radius; dy <= radius; dy++) {
        [loop] for (int dx = -radius; dx <= radius; dx++) {
            if (dx == 0 && dy == 0) continue;
            int2 q = int2(thread.xy) + int2(dx, dy);
            if (any(q < 0) || any(q >= int2(Dimensions.xy))) continue;
            uint qIdx = (uint)q.y * Dimensions.x + (uint)q.x;
            float4 nMat = GuideNormalMat[qIdx];
            if (nMat.w != mat0) continue;

            float3 n1 = normalize(nMat.xyz);
            float nAlign = saturate(dot(n0, n1));
            if (nAlign < 0.85) continue;

            float3 p1 = GuidePosDepth[qIdx].xyz;
            float planeDist = abs(dot(p1 - p0, n0));
            if (planeDist > Weights.z) continue;

            float3 a1 = GuideAlbedo[qIdx].rgb;
            float albedoDiff = length(a1 - a0);
            float wAlbedo = exp(-albedoDiff * albedoDiff / max(Weights.w, 1e-4));

            float4 sampleCol = InputColor[qIdx];
            if (!all(isfinite(sampleCol))) continue;
            if (abs(sampleCol.a - center.a) > 0.05 || (straightAlpha && sampleCol.a <= 1e-4)) continue;
            float3 sampleRgb = straightAlpha ? (sampleCol.rgb / sampleCol.a) : sampleCol.rgb;
            float sLum = dot(sampleRgb, float3(0.2126, 0.7152, 0.0722));
            float lumDiff = abs(sLum - centerLum);
            float wLum = exp(-lumDiff / max(0.35 + centerLum * 0.5, 0.1));

            float w = KernelWeight(dx, spacing) * KernelWeight(dy, spacing)
                * pow(nAlign, Weights.y)
                * exp(-planeDist * planeDist / max(Weights.z * Weights.z * 0.25, 1e-6))
                * wAlbedo * lerp(wLum, 1.0, uncertainty) * filterStrength;
            if (w > 1e-5) {
                sumRgb += sampleRgb * w;
                sumWeight += w;
            }
        }
    }
    float3 filteredRgb = sumRgb / sumWeight;
    OutputColor[idx] = float4(straightAlpha ? (filteredRgb * center.a) : filteredRgb, center.a);
}