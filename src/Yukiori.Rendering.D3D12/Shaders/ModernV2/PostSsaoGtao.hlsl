// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"

// M4 2-Pass Semantic-Masked Bilateral-Denoised GTAO in Linear HDR:
// - Pass 1 (PSSsaoRaw -> R8_UNorm): multi-slice IGN horizon search with clamped [2..48] px screen radius.
// - Pass 2 (PSSsaoBilateralComposite -> R16G16B16A16_Float): 5x5 spatial x linear-depth x world-normal bilateral filter.
// - Completely shields Face, Eye, Eyebrow, Eyelash, and Outline (MDA_SEM_SHIELD_SSAO | MDA_SEM_IS_OUTLINE) in both passes.
// - Applies ambient-tinted occlusion directly in Linear HDR space (never sRGB).

cbuffer PostCB : register(b2, space0)
{
    PostConstantsData g_Post;
};

// PSSsaoRaw:
//   g_Post.Metrics:     width, height, 1/width, 1/height
//   g_Post.Params0:     x=strength, y=radiusWorld, z=bias, w=power
//   g_Post.Params1:     x=enableSemanticShield (0/1), y=sampleCount (default 8), z=maxDistance, w=pad
//   g_Post.TexIndices0: x=depthTexIdx, y=worldNormalTexIdx, z=semanticMaskTexIdx, w=unused
float PSSsaoRaw(FullscreenVSOut input) : SV_Target0
{
    int2 maxCoord = max(int2(g_Post.Metrics.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);

    float centerDepth = LoadBindlessDepth(g_Post.TexIndices0.x, coord);
    if (centerDepth <= 0.0 || g_Post.Params0.x <= 1e-4)
        return 1.0;

    float4 semRaw = LoadBindless2D(g_Post.TexIndices0.z, coord);
    uint role, semFlags;
    float reactive, aoWeight;
    DecodeSemanticMask(semRaw, role, semFlags, reactive, aoWeight);

    bool shieldEnabled = g_Post.Params1.x > 0.5;
    if (shieldEnabled && ((semFlags & MDA_SEM_SHIELD_SSAO) != 0u || (semFlags & MDA_SEM_IS_OUTLINE) != 0u || aoWeight <= 1e-4))
        return 1.0;

    float2 uv = (float2(coord) + 0.5) * g_Post.Metrics.zw;
    float3 worldPos = ReconstructWorldPosition(uv, centerDepth);
    float3 worldN = SafeNormalize(LoadBindless2D(g_Post.TexIndices0.y, coord).xyz, float3(0.0, 1.0, 0.0));
    float linearDepth = max(LinearizeDepthFromWorldPos(worldPos), 0.1);

    // Project world radius using orthonormal camera up (orthographic + perspective safe), clamped to [2, 48] px like V1.
    float radiusWorld = max(g_Post.Params0.y, 0.05);
    float3 camFwd = SafeNormalize(g_CameraForwardAndNear.xyz, float3(0.0, 0.0, 1.0));
    float3 camUpHint = SafeNormalize(g_CameraUpAndFar.xyz, float3(0.0, 1.0, 0.0));
    float3 camRight = SafeNormalize(cross(camUpHint, camFwd), float3(1.0, 0.0, 0.0));
    float3 camOrthoUp = SafeNormalize(cross(camFwd, camRight), camUpHint);
    float4 pRadius = mul(float4(worldPos + camOrthoUp * radiusWorld, 1.0), g_ViewProjection);
    float2 ndcRadius = pRadius.xy / max(abs(pRadius.w), 1e-6);
    float2 uvRadius = float2(0.5 + 0.5 * ndcRadius.x, 0.5 - 0.5 * ndcRadius.y);
    float screenRadiusPx = clamp(length((uvRadius - uv) * g_Post.Metrics.xy), 2.0, 48.0);

    float maxDist = radiusWorld * 1.65;
    float maxDist2 = max(maxDist * maxDist, 1e-5);
    float invMaxDist2 = 1.0 / maxDist2;
    // Slight distance-adaptive bias suppresses D24 depth-quantization stipples on flat stage walls.
    float bias = clamp(g_Post.Params0.z + 0.0012 * linearDepth, 0.01, 0.45);

    int sampleCount = (int)(g_Post.Params1.y + 0.5);
    int slices = sampleCount >= 16 ? 8 : (sampleCount <= 4 ? 2 : 4);
    int steps = sampleCount >= 8 ? 4 : 3;

    float noiseAngle = InterleavedGradientNoise(input.Position.xy) * MDA_PI;
    float noiseStep = InterleavedGradientNoise(input.Position.xy + float2(17.0, 31.0));

    float occlusionSum = 0.0;
    [loop] for (int s = 0; s < slices; s++)
    {
        float phi = noiseAngle + ((float)s / (float)slices) * MDA_PI;
        float2 dirUv = float2(cos(phi), sin(phi)) * g_Post.Metrics.zw;

        [unroll] for (int side = -1; side <= 1; side += 2)
        {
            float sliceNoise = frac(noiseStep + float(s) * 0.381966 + (side > 0 ? 0.5 : 0.0));
            float maxHorizon = 0.0;
            [loop] for (int st = 0; st < steps; st++)
            {
                float fracDist = ((float)st + 0.35 + 0.65 * sliceNoise) / (float)steps;
                float pixelDist = max(1.0, fracDist * screenRadiusPx);
                float2 sampleUv = uv + dirUv * (pixelDist * (float)side);
                if (any(sampleUv < 0.0) || any(sampleUv > 1.0))
                    continue;

                float d = SampleBindlessDepthLevel(g_Post.TexIndices0.x, MDA_SAMPLER_POINT_CLAMP, sampleUv, 0.0);
                if (d <= 0.0)
                    continue;

                float3 delta = ReconstructWorldPosition(sampleUv, d) - worldPos;
                float dist2 = dot(delta, delta);
                if (dist2 <= 1e-6 || dist2 >= maxDist2)
                    continue;

                float elevation = dot(delta * rsqrt(dist2), worldN);
                float falloff = saturate(1.0 - dist2 * invMaxDist2);
                float occ = saturate((elevation - bias) / max(1.0 - bias, 0.1)) * falloff;
                maxHorizon = max(maxHorizon, occ);
            }
            occlusionSum += maxHorizon;
        }
    }

    float avgOcc = occlusionSum / float(slices * 2);
    float rawAo = saturate(1.0 - avgOcc * g_Post.Params0.x * (shieldEnabled ? aoWeight : 1.0));
    float finalAo = rawAo > 1e-5 ? pow(rawAo, max(g_Post.Params0.w, 0.25)) : 0.0;
    float maxRange = max(g_Post.Params1.z, 80.0);
    float distFade = 1.0 - smoothstep(maxRange * 0.7, maxRange, linearDepth);
    return saturate(lerp(1.0, finalAo, distFade));
}

// PSSsaoBilateralComposite:
//   g_Post.Metrics:     width, height, 1/width, 1/height
//   g_Post.Params1:     x=enableSemanticShield (0/1)
//   g_Post.TexIndices0: x=sceneColorHdrIdx, y=rawAoTexIdx, z=depthTexIdx, w=worldNormalTexIdx
//   g_Post.TexIndices1: x=semanticMaskTexIdx
float4 PSSsaoBilateralComposite(FullscreenVSOut input) : SV_Target0
{
    int2 maxCoord = max(int2(g_Post.Metrics.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);

    float4 sceneColor = LoadBindless2D(g_Post.TexIndices0.x, coord);
    float centerDepth = LoadBindlessDepth(g_Post.TexIndices0.z, coord);
    if (centerDepth <= 0.0)
        return sceneColor;

    float4 semRaw = LoadBindless2D(g_Post.TexIndices1.x, coord);
    uint role, semFlags;
    float reactive, aoWeight;
    DecodeSemanticMask(semRaw, role, semFlags, reactive, aoWeight);

    bool shieldEnabled = g_Post.Params1.x > 0.5;
    if (shieldEnabled && ((semFlags & MDA_SEM_SHIELD_SSAO) != 0u || (semFlags & MDA_SEM_IS_OUTLINE) != 0u || aoWeight <= 1e-4))
        return sceneColor;

    float centerAo = LoadBindlessDepth(g_Post.TexIndices0.y, coord);
    float2 centerUv = (float2(coord) + 0.5) * g_Post.Metrics.zw;
    float3 centerWorld = ReconstructWorldPosition(centerUv, centerDepth);
    float centerLinZ = max(LinearizeDepthFromWorldPos(centerWorld), 0.1);
    float3 centerN = SafeNormalize(LoadBindless2D(g_Post.TexIndices0.w, coord).xyz, float3(0.0, 1.0, 0.0));
    float depthSigma = max(centerLinZ * 0.055, 0.20);

    float aoSum = centerAo;
    float weightSum = 1.0;
    static const float kSpatial[3] = { 1.0, 0.72, 0.36 };

    // Dilated stride-2 bilateral 5x5 covers a 9x9 span to smooth wall/cloth horizon grain in a single pass.
    [unroll] for (int dy = -2; dy <= 2; dy++)
    {
        [unroll] for (int dx = -2; dx <= 2; dx++)
        {
            if (dx == 0 && dy == 0)
                continue;
            int stepMul = (abs(dx) == 2 || abs(dy) == 2) ? 2 : 1;
            int2 sc = clamp(coord + int2(dx, dy) * stepMul, int2(0, 0), maxCoord);
            float sd = LoadBindlessDepth(g_Post.TexIndices0.z, sc);
            if (sd <= 0.0)
                continue;

            if (shieldEnabled)
            {
                uint sRole, sFlags;
                float sReact, sAoW;
                DecodeSemanticMask(LoadBindless2D(g_Post.TexIndices1.x, sc), sRole, sFlags, sReact, sAoW);
                if ((sFlags & MDA_SEM_SHIELD_SSAO) != 0u || (sFlags & MDA_SEM_IS_OUTLINE) != 0u || sAoW <= 1e-4)
                    continue;
            }

            float3 sWorld = ReconstructWorldPosition((float2(sc) + 0.5) * g_Post.Metrics.zw, sd);
            float sLinZ = LinearizeDepthFromWorldPos(sWorld);
            float depthDiff = abs(sLinZ - centerLinZ) / depthSigma;
            float wDepth = exp(-depthDiff * depthDiff);

            float3 sN = SafeNormalize(LoadBindless2D(g_Post.TexIndices0.w, sc).xyz, centerN);
            float wNorm = pow(saturate(dot(sN, centerN)), 4.0);

            float wSpatial = kSpatial[abs(dx)] * kSpatial[abs(dy)];
            float w = wSpatial * wDepth * wNorm;
            aoSum += LoadBindlessDepth(g_Post.TexIndices0.y, sc) * w;
            weightSum += w;
        }
    }

    float ao = saturate(aoSum / max(weightSum, 1e-5));
    // Subtle ambient-tinted Linear HDR occlusion (clamped <= 1.0 so HDR skies never invert AO into brightening)
    float3 aoFloorTint = min(max(MdaV2AmbientTint(MdaV2PixelSkyCharacter(semRaw, semFlags)) * 0.32, float3(0.06, 0.05, 0.08)), float3(0.85, 0.85, 0.85));
    float3 aoTint = min(lerp(aoFloorTint, float3(1.0, 1.0, 1.0), ao), float3(1.0, 1.0, 1.0));
    return float4(SanitizeHdr(sceneColor.rgb * aoTint), saturate(sceneColor.a));
}
