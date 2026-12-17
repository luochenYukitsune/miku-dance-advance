// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer UpsampleConstants : register(b0) {
    uint4 Dimensions;
    float4 ViewGuide;
    float4 CameraEyeOrtho;
};
Texture2D<float4> FullPosition : register(t0);
Texture2D<float4> FullNormal : register(t1);
Texture2D<float4> HalfPosition : register(t2);
Texture2D<float4> HalfNormal : register(t3);
StructuredBuffer<float4> HalfIndirect : register(t4);
RWStructuredBuffer<float4> FullIndirect : register(u0);

bool UnitVector(float3 value, out float3 unit) {
    unit = 0;
    if (!all(isfinite(value))) return false;
    float scale = max(abs(value.x), max(abs(value.y), abs(value.z)));
    if (!(scale > 0.0)) return false;
    value /= scale;
    float magnitude = length(value);
    if (!isfinite(magnitude) || !(magnitude > 0.0)) return false;
    unit = value / magnitude;
    return all(isfinite(unit));
}

float BlendFinite(float a, float b, float t) {
    precise float result = (a >= 0.0) == (b >= 0.0) ? a + (b - a) * t : a * (1.0 - t) + b * t;
    return clamp(result, min(a, b), max(a, b));
}

float4 BlendFinite4(float4 a, float4 b, float t) {
    return float4(
        BlendFinite(a.x, b.x, t),
        BlendFinite(a.y, b.y, t),
        BlendFinite(a.z, b.z, t),
        BlendFinite(a.w, b.w, t));
}

float ComputePixelWorldSize(float3 worldPos) {
    if (ViewGuide.w > 0.0 && all(isfinite(ViewGuide))) {
        float viewDepth = CameraEyeOrtho.w > 0.5
            ? max(abs(dot(worldPos - CameraEyeOrtho.xyz, ViewGuide.xyz)), 1e-4)
            : 1.0;
        float s = ViewGuide.w * viewDepth;
        if (isfinite(s) && s > 1e-4) return s;
    }
    return max(length(worldPos) * 0.002, 1e-4);
}

[numthreads(8, 8, 1)]
void UpsampleCS(uint3 thread : SV_DispatchThreadID) {
    if (thread.x >= Dimensions.x || thread.y >= Dimensions.y) return;
    uint fullIndex = thread.y * Dimensions.x + thread.x;
    float4 fullPos = FullPosition.Load(int3(thread.xy, 0));
    float4 fullNorm = FullNormal.Load(int3(thread.xy, 0));
    float3 n0;
    if (!all(isfinite(fullPos)) || !all(isfinite(fullNorm)) || fullNorm.w < 1.0
        || fullPos.w < 0.0 || fullPos.w > 1.0 || !UnitVector(fullNorm.xyz, n0)) {
        FullIndirect[fullIndex] = 0;
        return;
    }

    float pixelWorldSize = ComputePixelWorldSize(fullPos.xyz);
    float2 halfCoord = (float2(thread.xy) + 0.5) * 0.5 - 0.5;
    int2 baseHalf = int2(floor(halfCoord));
    float2 fracHalf = halfCoord - float2(baseHalf);
    int2 maxHalf = int2(Dimensions.zw) - 1;

    float4 accum = 0;
    float totalWeight = 0;
    [unroll] for (int dy = 0; dy < 2; dy++) {
        [unroll] for (int dx = 0; dx < 2; dx++) {
            int2 tap = clamp(baseHalf + int2(dx, dy), int2(0, 0), maxHalf);
            float spatialW = (dx == 0 ? (1.0 - fracHalf.x) : fracHalf.x)
                           * (dy == 0 ? (1.0 - fracHalf.y) : fracHalf.y);
            if (!(spatialW > 0.0)) continue;
            float4 halfPos = HalfPosition.Load(int3(tap, 0));
            float4 halfNorm = HalfNormal.Load(int3(tap, 0));
            float4 halfGi = HalfIndirect[(uint)tap.y * Dimensions.z + (uint)tap.x];
            float3 n1;
            if (!all(isfinite(halfPos)) || !all(isfinite(halfNorm)) || !all(isfinite(halfGi))
                || halfNorm.w < 1.0 || any(halfGi.rgb < 0.0) || halfGi.a < 0.0
                || !UnitVector(halfNorm.xyz, n1)) continue;
            float ndot = saturate(dot(n0, n1));
            if (ndot < 0.5) continue;
            float wNormal = pow(ndot, 16.0);
            float3 delta = halfPos.xyz - fullPos.xyz;
            float planeErr = max(abs(dot(delta, n0)), abs(dot(delta, n1))) / pixelWorldSize;
            float distErr = length(delta) / pixelWorldSize;
            float wPlane = exp2(-(planeErr * planeErr) * 0.25);
            float wDist = exp2(-(distErr * distErr) * 0.02);
            float w = spatialW * wNormal * wPlane * wDist;
            if (!isfinite(w) || !(w > 1e-8)) continue;
            float next = totalWeight + w;
            accum = totalWeight == 0.0 ? halfGi : BlendFinite4(accum, halfGi, w / next);
            totalWeight = next;
        }
    }

    if (totalWeight > 1e-6 && all(isfinite(accum))) {
        FullIndirect[fullIndex] = float4(max(accum.rgb, 0.0), saturate(accum.a));
        return;
    }

    // Fallback across 3x3 half-res neighborhood for thin silhouettes and steep boundaries.
    int2 centerHalf = clamp(int2(thread.xy) / 2, int2(0, 0), maxHalf);
    float4 bestGi = float4(0, 0, 0, 1);
    float bestScore = 0.0;
    [unroll] for (int dy = -1; dy <= 1; dy++) {
        [unroll] for (int dx = -1; dx <= 1; dx++) {
            int2 tap = clamp(centerHalf + int2(dx, dy), int2(0, 0), maxHalf);
            float4 halfPos = HalfPosition.Load(int3(tap, 0));
            float4 halfNorm = HalfNormal.Load(int3(tap, 0));
            float4 halfGi = HalfIndirect[(uint)tap.y * Dimensions.z + (uint)tap.x];
            float3 n1;
            if (!all(isfinite(halfPos)) || !all(isfinite(halfNorm)) || !all(isfinite(halfGi))
                || halfNorm.w < 1.0 || any(halfGi.rgb < 0.0) || halfGi.a < 0.0
                || !UnitVector(halfNorm.xyz, n1)) continue;
            float ndot = max(saturate(dot(n0, n1)), 0.05);
            float3 delta = halfPos.xyz - fullPos.xyz;
            float planeErr = max(abs(dot(delta, n0)), abs(dot(delta, n1))) / pixelWorldSize;
            float distErr = length(delta) / pixelWorldSize;
            float score = pow(ndot, 8.0) * exp2(-(planeErr * planeErr) * 0.1) * exp2(-(distErr * distErr) * 0.01);
            if (isfinite(score) && score > bestScore) {
                bestScore = score;
                bestGi = halfGi;
            }
        }
    }
    FullIndirect[fullIndex] = float4(max(bestGi.rgb, 0.0), saturate(bestGi.a));
}