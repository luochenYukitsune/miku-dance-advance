// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"

// M4 Semantic-Masked Scene-Aware DepthRim in Linear HDR:
// - Strictly applied ONLY to pixels with MDA_SEM_ALLOW_RIM_LIGHT (Characters ONLY — NEVER Stage buildings or Outlines!).
// - Uses V1 DepthRim.hlsl's 4-direction dual-ring sampling + reciprocal view-depth (1/z) flat-plane suppression
//   so steep tilted planes never produce false rim streaks while silhouettes stay razor-crisp.
// - Modulates rim color by scene primary light + low-frequency sky tint so rim matches scene mood naturally.
// - Orthographic-safe view vector and reciprocal-depth handling.

cbuffer PostCB : register(b2, space0)
{
    PostConstantsData g_Post;
};

// g_Post.Metrics:     width, height, 1/width, 1/height
// g_Post.Params0:     x=strength, y=widthPixels, z=depthThreshold, w=rimEdge (Fresnel threshold)
// g_Post.Params1:     x=enableSemanticMask (0/1), y=lightBias, z=pad, w=pad
// g_Post.Color0:      rgb = user rim tint override (1,1,1 = pure scene-aware), a = overrideMix
// g_Post.TexIndices0: x=sceneColorHdrIdx, y=depthTexIdx, z=worldNormalTexIdx, w=semanticMaskTexIdx

float EvalDepthJumpV2(float centerDist, float zSample, float zOpp, bool isOrtho, float threshold)
{
    float expectedZ = centerDist;
    if (isOrtho)
    {
        expectedZ = max(2.0 * centerDist - zOpp, centerDist);
    }
    else if (centerDist > 1e-5 && zOpp > 1e-5)
    {
        // Screen-space reciprocal view depth (1/z) is linear across a flat perspective plane,
        // preventing false rim on steep tilted surfaces even at wide WidthPixels.
        float predInvZ = 2.0 / centerDist - 1.0 / zOpp;
        if (predInvZ > 1e-6)
            expectedZ = max(1.0 / predInvZ, centerDist);
    }
    return saturate((zSample - expectedZ - threshold * 0.5) / max(threshold, 1e-4));
}

float EvalRingRimV2(
    int2 coord,
    int2 size,
    float centerDist,
    float threshold,
    float radiusPixels,
    float2 lightUvDir,
    float hasScreenLight,
    float lightBias,
    bool isOrtho)
{
    static const float2 kDirs[4] =
    {
        float2(1.0, 0.0),
        float2(0.0, 1.0),
        float2(0.70710678, 0.70710678),
        float2(-0.70710678, 0.70710678)
    };

    float maxRim = 0.0;
    [unroll] for (int i = 0; i < 4; i++)
    {
        float2 d = kDirs[i];
        int2 step = int2(d * radiusPixels + sign(d) * 0.5);
        if (step.x == 0 && step.y == 0)
            continue;

        int2 coordP = coord + step;
        int2 coordM = coord - step;

        bool outP = any(coordP < 0) || any(coordP >= size);
        bool outM = any(coordM < 0) || any(coordM >= size);

        float rawP = outP ? 0.0 : LoadBindlessDepth(g_Post.TexIndices0.y, coordP);
        float rawM = outM ? 0.0 : LoadBindlessDepth(g_Post.TexIndices0.y, coordM);

        bool bgP = !outP && rawP <= 0.0;
        bool bgM = !outM && rawM <= 0.0;

        float2 uvP = (float2(coordP) + 0.5) * g_Post.Metrics.zw;
        float2 uvM = (float2(coordM) + 0.5) * g_Post.Metrics.zw;

        float zP = (outP || bgP)
            ? (centerDist + threshold * 8.0)
            : LinearizeDepthFromWorldPos(ReconstructWorldPosition(uvP, rawP));
        float zM = (outM || bgM)
            ? (centerDist + threshold * 8.0)
            : LinearizeDepthFromWorldPos(ReconstructWorldPosition(uvM, rawM));

        float discP = (outP || (!bgP && outM)) ? 0.0 : (bgP ? 1.0 : EvalDepthJumpV2(centerDist, zP, zM, isOrtho, threshold));
        float discM = (outM || (!bgM && outP)) ? 0.0 : (bgM ? 1.0 : EvalDepthJumpV2(centerDist, zM, zP, isOrtho, threshold));

        float alignP = lerp(0.75, smoothstep(-0.15, 0.55, dot(d, lightUvDir)), hasScreenLight);
        float alignM = lerp(0.75, smoothstep(-0.15, 0.55, dot(-d, lightUvDir)), hasScreenLight);

        float wP = lerp(1.0, alignP, lightBias);
        float wM = lerp(1.0, alignM, lightBias);

        maxRim = max(maxRim, max(discP * wP, discM * wM));
    }
    return maxRim;
}

float4 PSDepthRim(FullscreenVSOut input) : SV_Target0
{
    int2 size = max(int2(g_Post.Metrics.xy), int2(1, 1));
    int2 maxCoord = size - 1;
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);

    float4 sceneColor = LoadBindless2D(g_Post.TexIndices0.x, coord);
    float centerDepth = LoadBindlessDepth(g_Post.TexIndices0.y, coord);
    if (centerDepth <= 0.0 || g_Post.Params0.x <= 1e-4)
        return sceneColor;

    float4 semRaw = LoadBindless2D(g_Post.TexIndices0.w, coord);
    uint role, semFlags;
    float reactive, aoWeight;
    DecodeSemanticMask(semRaw, role, semFlags, reactive, aoWeight);

    bool semanticMaskEnabled = g_Post.Params1.x > 0.5;
    if (semanticMaskEnabled && ((semFlags & MDA_SEM_ALLOW_RIM_LIGHT) == 0u || (semFlags & MDA_SEM_IS_OUTLINE) != 0u || (semFlags & MDA_SEM_IS_CHARACTER) == 0u))
        return sceneColor;

    float2 centerUv = (float2(coord) + 0.5) * g_Post.Metrics.zw;
    float3 worldPos = ReconstructWorldPosition(centerUv, centerDepth);
    float3 worldN = SafeNormalize(LoadBindless2D(g_Post.TexIndices0.z, coord).xyz, float3(0.0, 1.0, 0.0));
    float3 viewDir = ComputeViewDirection(worldPos);
    float3 lightDir = SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));

    bool isOrtho = g_CameraEyeAndOrtho.w > 0.5;
    float centerDist = LinearizeDepthFromWorldPos(worldPos);
    float distScale = isOrtho ? 1.0 : max(abs(centerDist) * 0.05, 0.25);
    float threshold = max(g_Post.Params0.z * distScale, 1e-4);

    // Project primary light vector into pixel space (exact V1 perspective/ortho-safe projection)
    float stepLen = max(abs(centerDist) * 0.05, 0.1);
    float4 clipC = mul(float4(worldPos, 1.0), g_ViewProjection);
    float4 clipL = mul(float4(worldPos + lightDir * stepLen, 1.0), g_ViewProjection);
    float2 ndcC = clipC.xy / max(abs(clipC.w), 1e-6) * (clipC.w < 0.0 ? -1.0 : 1.0);
    float2 ndcL = clipL.xy / max(abs(clipL.w), 1e-6) * (clipL.w < 0.0 ? -1.0 : 1.0);
    float2 pxDelta = float2(ndcL.x - ndcC.x, -(ndcL.y - ndcC.y)) * g_Post.Metrics.xy * 0.5;
    float pxLen = length(pxDelta);
    float2 lightUvDir = pxLen > 1e-4 ? (pxDelta / pxLen) : float2(0.0, 0.0);
    float hasScreenLight = saturate(pxLen * 0.5);

    float lightBias = saturate(g_Post.Params1.y);
    float fullRadius = clamp(g_Post.Params0.y, 0.75, 2.5);
    float innerRadius = max(fullRadius * 0.45, 0.5);
    float edgeOuter = EvalRingRimV2(coord, size, centerDist, threshold, fullRadius, lightUvDir, hasScreenLight, lightBias, isOrtho);
    float edgeInner = EvalRingRimV2(coord, size, centerDist, threshold, innerRadius, lightUvDir, hasScreenLight, lightBias, isOrtho);
    float depthEdge = saturate(edgeOuter * 0.45 + edgeInner * 0.55);
    float celDepthEdge = smoothstep(0.18, 0.72, depthEdge);

    // Light-side and grazing Fresnel gating keep rim highlights strictly on sunlit silhouettes
    // instead of drawing a 360-degree bright sticker border over shadowed cloth and hair.
    float litSide = smoothstep(-0.22, 0.35, dot(worldN, lightDir));
    float lightGate = lerp(1.0, litSide, lightBias);
    float ndotv = saturate(dot(worldN, viewDir));
    float rimEdge = saturate(g_Post.Params0.w);
    float fresnel = smoothstep(rimEdge * 0.45, min(rimEdge + 0.22, 0.98), 1.0 - ndotv);
    float roleScale = (!semanticMaskEnabled || (semFlags & MDA_SEM_IS_FACE_OR_EYE) == 0u) ? 1.0 : 0.28;

    float rimFactor = saturate(celDepthEdge * (0.25 + 0.75 * fresnel) * lightGate * roleScale * g_Post.Params0.x * 1.05);

    // Scene-aware luminous rim tint (capped at 1.04 linear, strictly below default Bloom 1.05 soft-knee so
    // non-emissive silhouettes pop cleanly without false Bloom halo bleed or dark-room self-glow).
    float3 rawSceneRim = g_PrimaryLightColorAndFloor.rgb * max(g_PrimaryLightDirAndStrength.w, 0.0) * 0.78
        + MdaV2AmbientTint(MdaV2PixelSkyCharacter(semRaw, semFlags)) * 0.55;
    float3 sceneRimColor = max(rawSceneRim, float3(g_PrimaryLightColorAndFloor.w, g_PrimaryLightColorAndFloor.w, g_PrimaryLightColorAndFloor.w));
    sceneRimColor = ClampSaturationAndBrightness(sceneRimColor, 1.04, 0.68);
    float3 rimColor = lerp(sceneRimColor, g_Post.Color0.rgb, saturate(g_Post.Color0.a));

    float sceneAlpha = saturate(sceneColor.a);
    float3 baseHdr = SanitizeHdr(sceneColor.rgb);
    float luma = LuminanceRec709(baseHdr);
    float brightDamp = 1.0 - 0.12 * smoothstep(0.85, 1.25, luma);
    float darkRimScale = saturate(LuminanceRec709(sceneRimColor) * 4.0);
    float3 tintedRim = lerp(baseHdr * 1.15 + (0.06 * darkRimScale) * sceneAlpha, rimColor, 0.58);
    float3 rimOut = min(baseHdr + tintedRim * (rimFactor * brightDamp * sceneAlpha), max(baseHdr, float3(1.04, 1.04, 1.04) * sceneAlpha));
    return float4(SanitizeHdr(rimOut), sceneAlpha);
}
