// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"

// M3 Screen-Space Contact Shadow using Scene Depth + SemanticMask in Linear HDR:
// Short clip-space raymarch toward primary light adds crisp micro-grounding (chin, collar, shoes, cloth folds)
// while skipping Face/Eye/Eyebrow/Eyelash, Outlines, Translucent, and Sky.

cbuffer PostCB : register(b2, space0)
{
    PostConstantsData g_Post;
};

// g_Post.Metrics:     width, height, 1/width, 1/height
// g_Post.Params0:     x=strength, y=rayLengthWorld, z=thicknessWorld, w=stepCount (default 12)
// g_Post.TexIndices0: x=depthTexIdx, y=worldNormalTexIdx, z=semanticMaskTexIdx

float LoadContactDepth(int2 coord, uint sampleIndex)
{
#ifdef MDA_V2_CONTACT_MSAA
    return LoadBindlessDepthMs(g_Post.TexIndices0.x, coord, sampleIndex);
#else
    return LoadBindlessDepth(g_Post.TexIndices0.x, coord);
#endif
}

float4 LoadContactAttribute(uint index, int2 coord, uint sampleIndex)
{
#ifdef MDA_V2_CONTACT_MSAA
    return LoadBindless2DMs(index, coord, sampleIndex);
#else
    return LoadBindless2D(index, coord);
#endif
}

// The blend unit multiplies the existing HDR RGB by this tint and preserves alpha.
float4 PSContactShadow(FullscreenVSOut input
#ifdef MDA_V2_CONTACT_MSAA
    , uint sampleIndex : SV_SampleIndex
#endif
) : SV_Target0
{
#ifdef MDA_V2_CONTACT_MSAA
    float2 centerUv = EvaluateAttributeAtSample(input.Uv, sampleIndex);
#else
    uint sampleIndex = 0u;
    float2 centerUv = input.Uv;
#endif
    int2 maxCoord = max(int2(g_Post.Metrics.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);

    float centerDepth = LoadContactDepth(coord, sampleIndex);
    if (centerDepth <= 0.0 || g_Post.Params0.x <= 1e-4 || g_PrimaryLightDirAndStrength.w <= 1e-4)
        return 1.0;

    float4 semRaw = LoadContactAttribute(g_Post.TexIndices0.z, coord, sampleIndex);
    uint role, semFlags;
    float reactive, aoWeight;
    DecodeSemanticMask(semRaw, role, semFlags, reactive, aoWeight);

    bool isFaceOrEyeRole = (role == MDA_ROLE_FACE || role == MDA_ROLE_EYE || role == MDA_ROLE_EYEBROW || role == MDA_ROLE_EYELASH);
    if (isFaceOrEyeRole
        || (semFlags & MDA_SEM_IS_OUTLINE) != 0u
        || (semFlags & MDA_SEM_ALLOW_CONTACT_SHAD) == 0u
        || (semFlags & MDA_SEM_IS_FACE_OR_EYE) != 0u
        || (semFlags & MDA_SEM_IS_TRANSLUCENT) != 0u)
        return 1.0;

    float3 worldPos = ReconstructWorldPosition(centerUv, centerDepth);
    float3 worldN = SafeNormalize(LoadContactAttribute(g_Post.TexIndices0.y, coord, sampleIndex).xyz, float3(0.0, 1.0, 0.0));
    float3 lightDir = SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));

    // Back-facing pixels are already in terminator/shadow; fade smoothly near the terminator.
    float ndotl = dot(worldN, lightDir);
    if (ndotl < -0.04)
        return 1.0;
    float lightFacingFade = smoothstep(-0.04, 0.16, ndotl);

    float linearDepth = max(LinearizeDepthFromWorldPos(worldPos), 0.1);
    float distScale = clamp(linearDepth / 22.0, 0.45, 2.2);
    float rayLen = max(g_Post.Params0.y, 0.02) * distScale;
    float thickness = max(g_Post.Params0.z, 0.04) * distScale;
    float minDiff = (0.010 + 0.012 * (1.0 - saturate(ndotl))) * distScale;

    float3 startWorld = worldPos + worldN * (0.014 * distScale);
    float3 endWorld = startWorld + lightDir * rayLen;

    float4 startClip = mul(float4(startWorld, 1.0), g_ViewProjection);
    float4 endClip = mul(float4(endWorld, 1.0), g_ViewProjection);
    float startLinZ = LinearizeDepthFromWorldPos(startWorld);
    float endLinZ = LinearizeDepthFromWorldPos(endWorld);

    float jitter = InterleavedGradientNoise(input.Position.xy) - 0.5;
    int steps = clamp((int)round(g_Post.Params0.w), 10, 16);
    float occAccum = 0.0;
    float maxOcc = 0.0;

    [loop] for (int i = 1; i <= steps; i++)
    {
        float t = saturate((float(i) - 0.5 + 0.20 * jitter) / float(steps));
        float4 rayClip = lerp(startClip, endClip, t);
        if (rayClip.w <= 1e-4)
            break;
        float2 rayNdc = rayClip.xy / rayClip.w;
        float2 sampleUv = float2(0.5 + 0.5 * rayNdc.x, 0.5 - 0.5 * rayNdc.y);
        if (any(sampleUv < 0.002) || any(sampleUv > 0.998))
            break;

        float rayLinZ = lerp(startLinZ, endLinZ, t);
        if (rayLinZ <= 0.05)
            break;

        float sampleDevDepth = LoadContactDepth(int2(sampleUv * g_Post.Metrics.xy), sampleIndex);
        if (sampleDevDepth <= 0.0)
            continue;

        float3 sampleWorld = ReconstructWorldPosition(sampleUv, sampleDevDepth);
        float sampleLinZ = LinearizeDepthFromWorldPos(sampleWorld);

        float diff = rayLinZ - sampleLinZ;
        if (diff > minDiff * 0.70 && diff < thickness)
        {
            // Smooth continuous thickness & entry window avoids binary D24 speckling / pepper noise on collars & folds.
            float entryWeight = smoothstep(minDiff * 0.70, minDiff * 2.20, diff);
            float exitWeight = 1.0 - smoothstep(thickness * 0.45, thickness, diff);
            float edgeFade = 1.0 - smoothstep(0.60, 1.0, t);
            float stepOcc = entryWeight * exitWeight * edgeFade;
            occAccum += stepOcc;
            maxOcc = max(maxOcc, stepOcc);
        }
    }

    float hitFactor = lerp(saturate(occAccum / 2.8), maxOcc, 0.25);
    float shadowAmount = saturate(hitFactor * lightFacingFade * g_Post.Params0.x);
    bool isHairOrSkin = (role == MDA_ROLE_HAIR) || (role == MDA_ROLE_SKIN) || ((semFlags & MDA_SEM_IS_HAIR) != 0u);
    float3 baseFloor = isHairOrSkin ? float3(0.32, 0.30, 0.32) : float3(0.24, 0.23, 0.27);
    float3 shadowFloor = min(max(MdaV2AmbientTint(MdaV2PixelSkyCharacter(semRaw, semFlags)) * 0.48 + 0.22, baseFloor), float3(0.85, 0.85, 0.85));
    float effStrength = (role == MDA_ROLE_HAIR || ((semFlags & MDA_SEM_IS_HAIR) != 0u)) ? (shadowAmount * 0.85) : shadowAmount;
    float3 shadowTint = min(lerp(float3(1.0, 1.0, 1.0), shadowFloor, effStrength), float3(1.0, 1.0, 1.0));
    return float4(shadowTint, 1.0);
}
