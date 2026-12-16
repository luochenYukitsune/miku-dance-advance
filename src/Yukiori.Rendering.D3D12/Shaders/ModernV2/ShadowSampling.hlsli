// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#ifndef MDA_MODERN_V2_SHADOW_SAMPLING_HLSLI
#define MDA_MODERN_V2_SHADOW_SAMPLING_HLSLI

#include "Common.hlsli"

// M3 Four-Layer Mature Anime Shadow System:
// 1. Per-Character Shadow Map (PCSM): tight XY + receiverBackExtension Z, world-space Texel Snapping,
//    world-texel-scaled Normal Offset Bias, Receiver-Plane Depth Bias (RPDB), 16-tap IGN-rotated Vogel Disk PCF.
//    Used by BOTH Characters (min(pcsm, csm)) AND Stage receivers inside the PCSM frustum (with 3% border fade)
//    so character shoe/body shadows sit razor-sharp and grounded on stage floors!
// 2. Decoupled 2-3 cascade Scene CSM for stage/environment with matching RPDB + 16-tap Vogel Disk PCF.
// 3. 8-tap anti-aliased Screen-Space Hair-on-Face Shadow calibrated to MMD world scale (1 unit ≈ 8 cm)
//    with gentle overhead drop and warm skin-shadow tinting (eyes attenuated to 0.25x).
// 4. Clean FaceSDF + Hair shadow composition (ZERO 90% suppression!).

// World-Space Normal Offset Bias scaled by actual shadow texel world size and sin(theta).
// Normalizes g_ShadowTuning.z relative to its 0.015 default so UI/option ranges stay stable.
float3 MdaV2ApplyWorldNormalOffsetBias(float3 worldPos, float3 worldNormal, float3 lightDir, float texelWorldSize)
{
    float ndotl = saturate(dot(worldNormal, lightDir));
    float sinTheta = sqrt(max(1.0 - ndotl * ndotl, 0.0));
    float biasScale = clamp(g_ShadowTuning.z / 0.015, 0.15, 3.0);
    float normalOffset = max(texelWorldSize, 1e-4) * (0.55 + 1.30 * sinTheta) * biasScale;
    return worldPos + worldNormal * normalOffset;
}

// Tighter world-space normal offset bias for high-resolution character PCSM
// so thin collar, sleeve, and chin shadows stay anchored without Peter Panning.
float3 MdaV2ApplyPcsmWorldNormalOffsetBias(float3 worldPos, float3 worldNormal, float3 lightDir, float texelWorldSize)
{
    float ndotl = saturate(dot(worldNormal, lightDir));
    float sinTheta = sqrt(max(1.0 - ndotl * ndotl, 0.0));
    float biasScale = clamp(g_ShadowTuning.z / 0.015, 0.15, 3.0);
    float normalOffset = max(texelWorldSize, 1e-4) * (0.38 + 0.95 * sinTheta) * biasScale;
    return worldPos + worldNormal * normalOffset;
}

// Legacy helper retained for backward compatibility with external callers.
float3 MdaV2ApplyNormalOffsetBias(float3 worldPos, float3 worldNormal, float3 lightDir, float baseBias, float texelWorldScale)
{
    float ndotl = saturate(dot(worldNormal, lightDir));
    float sinTheta = sqrt(max(1.0 - ndotl * ndotl, 0.0));
    float biasScale = clamp(baseBias / 0.015, 0.15, 3.0);
    float normalOffset = max(texelWorldScale, 1e-4) * (0.60 + 1.40 * sinTheta) * biasScale;
    return worldPos + worldNormal * normalOffset;
}

// Receiver-Plane Depth Bias (The Witness / V1 OriginalFrameNative.hlsl):
// Computes d(ndc.z)/d(uv.x, uv.y) by transforming pre-branch world derivatives through the selected light matrix.
float2 MdaV2ComputeReceiverPlaneDepthGradient(float3 ndc, float3 worldDx, float3 worldDy, row_major float4x4 lightVp)
{
    float4 tx = mul(float4(worldDx, 0.0), lightVp);
    float4 ty = mul(float4(worldDy, 0.0), lightVp);
    float3 dx = tx.xyz - ndc * tx.w;
    float3 dy = ty.xyz - ndc * ty.w;
    float det = dx.x * dy.y - dx.y * dy.x;
    float scale = max(abs(dx.x * dy.y) + abs(dx.y * dy.x), 1e-20);
    if (abs(det) <= scale * 1e-5)
        return float2(0.0, 0.0);

    float2 grad = float2(dx.z * dy.y - dx.y * dy.z, dx.x * dy.z - dx.z * dy.x) / det;
    grad *= float2(2.0, -2.0); // NDC to texture UV (including Y flip)
    return all(isfinite(grad)) ? grad : float2(0.0, 0.0);
}

// 16-tap IGN-rotated Vogel Disk PCF with per-tap clamped Receiver-Plane Depth Bias and minimal epsilon.
float MdaV2SampleShadowVogel16(
    uint   shadowTexIdx,
    float2 uv,
    float  baseDepth,
    float2 texelUvSize,
    float  texelWorldSize,
    float  depthRange,
    float2 receiverDepthGrad,
    float  softness,
    float2 screenPixel)
{
    float safeRange = max(depthRange, 0.1);
    float eps = max(texelWorldSize * 0.22 / safeRange, 1.5e-5);
    float radius = max(softness, 0.0);
    if (radius < 0.05)
        return SampleBindlessShadowCmp(shadowTexIdx, uv, saturate(baseDepth - eps));

    float filterTexels = 1.65 * radius;
    float maxRpdb = (max(filterTexels * 2.5, 3.5) * max(texelWorldSize, 1e-4)) / safeRange;
    float rotOffset = InterleavedGradientNoise(screenPixel) * (2.0 * MDA_PI);
    static const float GOLDEN_ANGLE = 2.399963229728653;

    float sum = 0.0;
    [unroll] for (int tap = 0; tap < 16; tap++)
    {
        float r = sqrt((float(tap) + 0.5) * (1.0 / 16.0));
        float theta = float(tap) * GOLDEN_ANGLE + rotOffset;
        float2 disk = float2(cos(theta), sin(theta)) * r;
        float2 uvOff = disk * texelUvSize * filterTexels;
        float rpdb = clamp(dot(receiverDepthGrad, uvOff), -maxRpdb, maxRpdb);
        float tapDepth = saturate(baseDepth + rpdb - eps);
        sum += SampleBindlessShadowCmp(shadowTexIdx, uv + uvOff, tapDepth);
    }
    return sum * (1.0 / 16.0);
}

// Internal PCSM evaluation returning raw filtered visibility, bounds status, and smooth 3% border fade weight.
float MdaV2SamplePcsmRaw(
    float3 worldPos,
    float3 worldNormal,
    float3 lightDir,
    float2 screenPixel,
    float3 worldDx,
    float3 worldDy,
    out bool  inBounds,
    out float edgeWeight)
{
    inBounds = false;
    edgeWeight = 0.0;
    if (g_PcsmMetrics.w < 0.5 || g_ShadowTexIndices.x == MDA_INVALID_RESOURCE)
        return 1.0;

    float texelWorld = (g_PcsmWorldMetrics.w > 0.5)
        ? max(g_PcsmWorldMetrics.x, g_PcsmWorldMetrics.y)
        : max(g_PcsmMetrics.x, g_PcsmMetrics.y) * max(g_PcsmMetrics.z, 1.0) * 0.5;
    float depthRange = (g_PcsmWorldMetrics.w > 0.5)
        ? max(g_PcsmWorldMetrics.z, 0.1)
        : max(g_PcsmMetrics.z, 0.1);

    float3 biasedPos = MdaV2ApplyPcsmWorldNormalOffsetBias(worldPos, worldNormal, lightDir, texelWorld);
    float4 clipPos = mul(float4(biasedPos, 1.0), g_PcsmLightViewProj);
    float3 ndc = clipPos.xyz / max(abs(clipPos.w), 1e-6);
    float2 uv = float2(0.5 + 0.5 * ndc.x, 0.5 - 0.5 * ndc.y);

    if (uv.x <= 0.002 || uv.x >= 0.998 || uv.y <= 0.002 || uv.y >= 0.998 || ndc.z <= 0.0 || ndc.z >= 1.0)
        return 1.0;

    inBounds = true;
    // Smooth 3% border fadeout prevents any visible PCSM frustum seam on ground planes.
    float fadeX = min(smoothstep(0.002, 0.032, uv.x), smoothstep(0.002, 0.032, 1.0 - uv.x));
    float fadeY = min(smoothstep(0.002, 0.032, uv.y), smoothstep(0.002, 0.032, 1.0 - uv.y));
    float fadeZ = smoothstep(0.0, 0.03, 1.0 - ndc.z);
    edgeWeight = saturate(min(fadeX, fadeY) * fadeZ);

    float2 rpdbGrad = MdaV2ComputeReceiverPlaneDepthGradient(ndc, worldDx, worldDy, g_PcsmLightViewProj);
    return MdaV2SampleShadowVogel16(
        g_ShadowTexIndices.x, uv, ndc.z,
        g_PcsmMetrics.xy, texelWorld, depthRange,
        rpdbGrad, g_ShadowTuning.x * 0.95, screenPixel);
}

float MdaV2SamplePcsm(float3 worldPos, float3 worldNormal, float3 lightDir, float2 screenPixel, float3 worldDx, float3 worldDy, out bool inBounds)
{
    float edgeWeight = 0.0;
    float rawVis = MdaV2SamplePcsmRaw(worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy, inBounds, edgeWeight);
    if (!inBounds)
        return 1.0;
    // Gentle edge smoothing avoids amplifying 16-tap IGN variance into grainy penumbras.
    float vis = smoothstep(0.03, 0.97, rawVis);
    return lerp(1.0, vis, edgeWeight);
}

float MdaV2SamplePcsm(float3 worldPos, float3 worldNormal, float3 lightDir, float2 screenPixel, out bool inBounds)
{
    float3 worldDx = ddx(worldPos);
    float3 worldDy = ddy(worldPos);
    return MdaV2SamplePcsm(worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy, inBounds);
}

float MdaV2SampleCsmCascade(
    int cascadeIdx,
    float3 worldPos,
    float3 worldNormal,
    float3 lightDir,
    float2 screenPixel,
    float3 worldDx,
    float3 worldDy,
    out bool inBounds)
{
    inBounds = false;
    float4x4 lightVp = (cascadeIdx == 0) ? g_CsmLightViewProj0 : ((cascadeIdx == 1) ? g_CsmLightViewProj1 : g_CsmLightViewProj2);
    uint texIdx = (cascadeIdx == 0) ? g_ShadowTexIndices.y : ((cascadeIdx == 1) ? g_ShadowTexIndices.z : g_ShadowTexIndices.w);
    float invRes = (cascadeIdx == 0) ? g_CsmTexelSizes.x : ((cascadeIdx == 1) ? g_CsmTexelSizes.y : g_CsmTexelSizes.z);
    if (texIdx == MDA_INVALID_RESOURCE || invRes <= 0.0)
        return 1.0;

    float texelWorld = (g_CsmWorldTexelSizes.w > 0.5)
        ? ((cascadeIdx == 0) ? g_CsmWorldTexelSizes.x : ((cascadeIdx == 1) ? g_CsmWorldTexelSizes.y : g_CsmWorldTexelSizes.z))
        : (invRes * ((cascadeIdx == 0) ? 24.0 : ((cascadeIdx == 1) ? 64.0 : 140.0)));
    float depthRange = (g_CsmWorldTexelSizes.w > 0.5)
        ? max((cascadeIdx == 0) ? g_CsmDepthRanges.x : ((cascadeIdx == 1) ? g_CsmDepthRanges.y : g_CsmDepthRanges.z), 0.1)
        : 120.0;

    float3 biasedPos = MdaV2ApplyWorldNormalOffsetBias(worldPos, worldNormal, lightDir, texelWorld);
    float4 clipPos = mul(float4(biasedPos, 1.0), lightVp);
    float3 ndc = clipPos.xyz / max(abs(clipPos.w), 1e-6);
    float2 uv = float2(0.5 + 0.5 * ndc.x, 0.5 - 0.5 * ndc.y);

    if (uv.x <= 0.002 || uv.x >= 0.998 || uv.y <= 0.002 || uv.y >= 0.998 || ndc.z <= 0.0 || ndc.z >= 1.0)
        return 1.0;

    inBounds = true;
    float2 rpdbGrad = MdaV2ComputeReceiverPlaneDepthGradient(ndc, worldDx, worldDy, lightVp);
    return MdaV2SampleShadowVogel16(
        texIdx, uv, ndc.z,
        float2(invRes, invRes), texelWorld, depthRange,
        rpdbGrad, g_ShadowTuning.y, screenPixel);
}

float MdaV2SampleSceneCsm(float3 worldPos, float3 worldNormal, float3 lightDir, float2 screenPixel, float3 worldDx, float3 worldDy)
{
    if (g_CsmTexelSizes.w < 0.5)
        return 1.0;

    int cascadeCount = (int)round(g_CsmSplitDepths.w);
    if (cascadeCount <= 0)
        return 1.0;

    float viewDepth = max(LinearizeDepthFromWorldPos(worldPos), 0.0);
    int selected = 0;
    if (cascadeCount >= 2 && viewDepth > g_CsmSplitDepths.x)
        selected = 1;
    if (cascadeCount >= 3 && viewDepth > g_CsmSplitDepths.y)
        selected = 2;
    if (viewDepth > g_CsmSplitDepths.z)
        return 1.0;

    bool in0 = false;
    float vis0 = MdaV2SampleCsmCascade(selected, worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy, in0);
    if (!in0)
    {
        if (selected + 1 < cascadeCount)
        {
            bool inFallback = false;
            float visFallback = MdaV2SampleCsmCascade(selected + 1, worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy, inFallback);
            return inFallback ? visFallback : 1.0;
        }
        return 1.0;
    }

    // Smooth cascade transition band prevents visible seam lines on stages.
    float splitFar = (selected == 0) ? g_CsmSplitDepths.x : ((selected == 1) ? g_CsmSplitDepths.y : g_CsmSplitDepths.z);
    float fadeBand = max(splitFar * 0.10, 0.5);
    if (selected + 1 < cascadeCount && viewDepth > splitFar - fadeBand)
    {
        bool in1 = false;
        float vis1 = MdaV2SampleCsmCascade(selected + 1, worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy, in1);
        if (in1)
        {
            float blend = saturate((viewDepth - (splitFar - fadeBand)) / fadeBand);
            return lerp(vis0, vis1, blend);
        }
    }
    return vis0;
}

float MdaV2SampleSceneCsm(float3 worldPos, float3 worldNormal, float3 lightDir, float2 screenPixel)
{
    float3 worldDx = ddx(worldPos);
    float3 worldDy = ddy(worldPos);
    return MdaV2SampleSceneCsm(worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy);
}

// Character shadow composition: high-res millimeter PCSM intersected with stage CSM so both
// character self-shadows and overhanging stage roofs/pillars shadow characters seamlessly.
// PCSM stays 100% crisp; stage CSM uses a gentle stylized receive floor (0.22) so characters stepping into
// building shade never collapse to black while stage ground shadows (MdaV2SampleStageShadow) stay razor sharp.
float MdaV2SampleCharacterShadow(float3 worldPos, float3 worldNormal, float3 lightDir, float2 screenPixel, float3 worldDx, float3 worldDy)
{
    bool inPcsm = false;
    float pcsmVis = MdaV2SamplePcsm(worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy, inPcsm);
    float csmVis = MdaV2SampleSceneCsm(worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy);
    float charCsmVis = lerp(0.22, 1.0, csmVis);
    return inPcsm ? min(pcsmVis, charCsmVis) : charCsmVis;
}

float MdaV2SampleCharacterShadow(float3 worldPos, float3 worldNormal, float3 lightDir, float2 screenPixel)
{
    float3 worldDx = ddx(worldPos);
    float3 worldDy = ddy(worldPos);
    return MdaV2SampleCharacterShadow(worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy);
}

// Stage / ground shadow composition: samples scene CSM AND intersects with 2048x2048 PCSM
// (with 3% border fadeout) whenever the ground/wall lies inside the character's extended PCSM frustum,
// delivering razor-sharp grounded shadows right under the character's shoes!
float MdaV2SampleStageShadow(float3 worldPos, float3 worldNormal, float3 lightDir, float2 screenPixel, float3 worldDx, float3 worldDy)
{
    float csmVis = MdaV2SampleSceneCsm(worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy);
    bool inPcsm = false;
    float edgeWeight = 0.0;
    float pcsmRaw = MdaV2SamplePcsmRaw(worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy, inPcsm, edgeWeight);
    if (!inPcsm || edgeWeight <= 1e-4)
        return csmVis;
    float pcsmBlended = lerp(1.0, pcsmRaw, edgeWeight);
    return min(csmVis, pcsmBlended);
}

float MdaV2SampleStageShadow(float3 worldPos, float3 worldNormal, float3 lightDir, float2 screenPixel)
{
    float3 worldDx = ddx(worldPos);
    float3 worldDy = ddy(worldPos);
    return MdaV2SampleStageShadow(worldPos, worldNormal, lightDir, screenPixel, worldDx, worldDy);
}

// Decoupled Scene CSM stage-shadow probe for faces and eyes.
// Probes ahead of the head toward the primary light so stage architecture shadows faces/eyes
// without introducing 3D PCSM self-shadow artifacts across facial features.
float MdaV2SampleFaceStageShadow(DrawConstantsData mat, float3 worldPos, float3 lightDir, float2 screenPixel, bool isEye)
{
    float3 headFwd = SafeNormalize(mat.FaceBasisForward.xyz, float3(0.0, 0.0, -1.0));
    float3 safeLight = SafeNormalize(lightDir, float3(0.0, 1.0, 0.0));
    float3 probePos = mat.FaceCenterWorld.xyz + headFwd * 1.45 + safeLight * 1.60;
    // Constant screen coord keeps IGN rotation uniform across the spatially constant head probe (zero face/eye grain).
    float csmVis = MdaV2SampleSceneCsm(probePos, safeLight, safeLight, float2(0.0, 0.0), float3(0.0, 0.0, 0.0), float3(0.0, 0.0, 0.0));
    return isEye ? lerp(0.35, 1.0, csmVis) : lerp(0.26, 1.0, csmVis);
}

// M3 Layer 3: 8-tap smooth Screen-Space Hair-on-Face Shadow calibrated to MMD scale (1 unit ≈ 8 cm).
// Projects a calibrated offset toward the primary light (with gentle downward overhead bias so bangs stay readable
// even under low-angle lighting) and evaluates an 8-tap anti-aliased depth thickness test.
float MdaV2SampleHairOnFaceShadow(float3 worldPos, float2 screenUv, float faceReceiveWeight)
{
    if (g_FrameFeatureFlags.z == 0u || g_AuxResourceIndices.x == MDA_INVALID_RESOURCE || faceReceiveWeight <= 1e-4)
        return 1.0;

    float strength = g_ShadowTuning2.y * saturate(faceReceiveWeight);
    if (strength <= 1e-4)
        return 1.0;

    float offsetWorld = clamp(g_ShadowTuning2.x * 0.45, 0.002, 0.14);
    float3 rawLight = SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    // Natural light-following direction with gentle vertical floor so bangs shadows hug hair tips cleanly without cutting across eyes.
    float3 hairLightDir = SafeNormalize(float3(rawLight.x, max(rawLight.y, 0.28), rawLight.z), float3(0.0, 1.0, 0.0));
    float3 lightStepWorld = worldPos + hairLightDir * offsetWorld;
    float4 stepClip = mul(float4(lightStepWorld, 1.0), g_ViewProjection);
    float2 stepNdc = stepClip.xy / max(abs(stepClip.w), 1e-6);
    float2 stepUv = float2(0.5 + 0.5 * stepNdc.x, 0.5 - 0.5 * stepNdc.y);

    // Clamp aspect-normalized screen-space UV offset into [0.0025, 0.0115] so bangs shadow hugs forehead hair tips across viewports.
    float aspect = max(g_ViewportMetrics.x * g_ViewportMetrics.w, 1e-4);
    float2 deltaUv = stepUv - screenUv;
    float2 aspectDelta = float2(deltaUv.x * aspect, deltaUv.y);
    float aspectLen = length(aspectDelta);
    if (aspectLen > 1e-5)
    {
        float clampedLen = clamp(aspectLen, 0.0025, 0.0115);
        aspectDelta *= (clampedLen / aspectLen);
        deltaUv = float2(aspectDelta.x / aspect, aspectDelta.y);
    }
    else
    {
        deltaUv = float2(0.0, -0.003);
    }

    float2 baseSampleUv = saturate(screenUv + deltaUv);
    float faceLinearDepth = LinearizeDepthFromWorldPos(worldPos);
    float thickness = max(g_ShadowTuning.w, 0.05);
    float2 tapStep = g_ViewportMetrics.zw * 1.10;

    static const float2 kHairTaps[8] =
    {
        float2(-0.85, -0.85),
        float2( 0.85, -0.85),
        float2(-0.85,  0.85),
        float2( 0.85,  0.85),
        float2( 0.00, -1.25),
        float2( 0.00,  1.25),
        float2(-1.25,  0.00),
        float2( 1.25,  0.00),
    };

    float occSum = 0.0;
    [unroll] for (int t = 0; t < 8; t++)
    {
        float2 tapUv = saturate(baseSampleUv + kHairTaps[t] * tapStep);
        float hairDeviceDepth = SampleBindlessDepthLevel(g_AuxResourceIndices.x, MDA_SAMPLER_POINT_CLAMP, tapUv, 0.0);
        if (hairDeviceDepth <= 0.0)
            continue;
        float3 hairWorldPos = ReconstructWorldPosition(tapUv, hairDeviceDepth);
        float hairLinearDepth = LinearizeDepthFromWorldPos(hairWorldPos);
        float depthDelta = faceLinearDepth - hairLinearDepth;
        if (depthDelta > 0.003 && depthDelta < thickness)
        {
            float entryIn = smoothstep(0.003, 0.018, depthDelta);
            float fadeOut = 1.0 - smoothstep(thickness * 0.72, thickness, depthDelta);
            occSum += entryIn * fadeOut;
        }
    }

    float celOcc = smoothstep(0.08, 0.65, occSum * 0.125);
    return 1.0 - strength * celOcc;
}

// Applies a clear warm-peach skin tint to Hair-on-Face shadow areas so bangs shadow looks translucent and anime-faithful
// without graying skin or double-darkening inside cheek shadows.
float3 MdaV2ApplyWarmHairShadowTint(float3 litColor, float3 albedo, float3 lightScale, float hairOnFaceVis)
{
    float shadowAmt = saturate(1.0 - hairOnFaceVis);
    if (shadowAmt <= 1e-4)
        return litColor;
    // Translucent airy warm-peach skin shadow tint in linear space
    float3 peachShadow = albedo * lightScale * float3(0.74, 0.56, 0.56);
    return lerp(litColor, min(litColor, peachShadow), saturate(shadowAmt * 0.75));
}

// M3 Layer 4: Clean FaceSDF + Hair Shadow composition (ZERO 90% suppression!).
float MdaV2EvaluateFaceSdfLighting(DrawConstantsData mat, float2 uv, float3 lightDir, float hairShadowVis)
{
    float3 fwd = SafeNormalize(mat.FaceBasisForward.xyz, float3(0.0, 0.0, -1.0));
    float3 right = SafeNormalize(mat.FaceBasisRight.xyz, float3(1.0, 0.0, 0.0));
    float2 xzRaw = float2(dot(lightDir, right), dot(lightDir, fwd));
    float xzLen = length(xzRaw);
    float2 lightXZ = xzLen > 1e-3 ? (xzRaw / xzLen) : float2(0.0, 1.0);

    float sdfUvX = lightXZ.x >= 0.0 ? uv.x : (1.0 - uv.x);
    float sdfThreshold = SampleBindless2DLevel(mat.TexIndices0.w, MDA_SAMPLER_LINEAR_CLAMP, float2(sdfUvX, uv.y), 0.0).r;

    // Angle parameter: 0 when light is directly in front of face, 1 when light is behind.
    float frontDot = lightXZ.y;
    float angleMetric = 1.0 - saturate(frontDot * 0.5 + 0.5);
    float sdfLit = smoothstep(angleMetric - 0.04, angleMetric + 0.04, sdfThreshold);

    // Compose FaceSDF with real Hair-on-Face shadow cleanly without suppressing hair shadow!
    return min(sdfLit, hairShadowVis);
}

#endif
