// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#ifndef MDA_MODERN_V2_LIGHTING_FEEDBACK_HLSLI
#define MDA_MODERN_V2_LIGHTING_FEEDBACK_HLSLI

#include "Common.hlsli"
#include "ShadowSampling.hlsli"
#include "SurfacePbr.hlsli"

// M4 Scene Lighting Feedback for Anime Characters:
// 1. Controllable PMX Material.Ambient convergence + dark-scene floor (prevents dead-white characters in dark rooms).
// 2. OpenLit / UTS3-style low-frequency chromatic ambient tint from Sky & RayGI with brightness/saturation Clamp.
//    Diffuse ambient stays strictly low-frequency; controlled prefiltered specular IBL is evaluated per-surface-class in SurfacePbr.hlsli
//    (with Face/Eye strictly excluded and character sky opt-in guardrails enforced).
// 3. Toon Multi-Light Banding + Clamp for extra Native Scene Lights (never corrupting FaceSDF).

// Gently converges character primary light chrominance toward its luminance axis so mild studio cool/warm bias
// never tints porcelain anime faces purple/blue while preserving strong colored stage lighting mood and full luminance.
float3 MdaV2ResolveCharacterPrimaryLight(float3 rawLightColor, bool isFaceOrEye)
{
    float3 c = SanitizeHdr(rawLightColor);
    float luma = LuminanceRec709(c);
    if (luma <= 1e-5)
        return c;
    float chromaKeep = isFaceOrEye ? 0.35 : 0.70;
    return max(lerp(float3(luma, luma, luma), c, chromaKeep), 0.0);
}

float3 MdaV2ComputeLowFrequencyAmbient(float3 worldNormal, bool protectPalette, bool isCharacter)
{
    // Base chromatic ambient tint precomputed on CPU from Sky/Environment/Scene Lighting.
    float3 skyUpper = MdaV2AmbientTint(isCharacter);
    float3 skyLower = MdaV2GroundTint(isCharacter);

    float hemi = saturate(worldNormal.y * 0.5 + 0.5);
    float3 envAmbient = lerp(skyLower, skyUpper, hemi);

    // Sample low-frequency irradiance cubemap when sky environment is active (diffuse irradiance ONLY — zero specular IBL!).
    if (MdaV2ReceivesSky(isCharacter) && g_GlobalTexIndices.z != MDA_INVALID_RESOURCE)
    {
        // OpenLit-style averaged low-frequency irradiance blend (worldNormal + gentle zenith bias avoids harsh shadow dips).
        float3 nAvg = SafeNormalize(lerp(worldNormal, float3(0.0, 1.0, 0.0), 0.35), float3(0.0, 1.0, 0.0));
        float3 irr = MdaV2SampleSkyRadiance(g_GlobalTexIndices.z, nAvg, 0.0);
        // Preserve outdoor/semi-outdoor readable sky fill floor while inheriting directional cubemap chrominance.
        float3 readableIrr = max(irr, envAmbient * 0.72);
        float irrBlend = saturate(g_AmbientTintAndStrength.w) * (protectPalette ? 0.35 : 1.0);
        envAmbient = lerp(envAmbient, readableIrr, irrBlend);
    }

    // Clamp brightness and saturation on characters so neon/HDR scenes tint atmosphere harmoniously without ruining cel palette.
    if (protectPalette)
    {
        float maxBright = max(g_AmbientClampParams.x, 0.1);
        float maxSat = saturate(g_AmbientClampParams.y);
        envAmbient = ClampSaturationAndBrightness(envAmbient, maxBright, maxSat);
    }
    return max(envAmbient, 0.0);
}

// Public plugin helper without material flags retains the semantic-role default.
float3 MdaV2ComputeLowFrequencyAmbient(float3 worldNormal, float2 screenUv, bool isCharacter)
{
    return MdaV2ComputeLowFrequencyAmbient(worldNormal, isCharacter, isCharacter);
}

float MdaV2ComputeRayGiOcclusionFactor(float2 screenUv)
{
    if ((g_FrameFeatureFlags.y & MDA_GI_FLAG_ENABLED) == 0u || g_AuxResourceIndices.y == MDA_INVALID_RESOURCE || g_ToneMapTints.w <= 1e-4)
        return 1.0;

    uint gw = max((uint)round(g_ViewportMetrics.x), 1u);
    uint gh = max((uint)round(g_ViewportMetrics.y), 1u);
    uint2 giCoord = uint2(clamp(screenUv * g_ViewportMetrics.xy, float2(0.0, 0.0), float2(gw - 1u, gh - 1u)));
    uint giOffset = (giCoord.y * gw + giCoord.x) * 16u;
    float4 giSample = asfloat(g_RawBuf[NonUniformResourceIndex(g_AuxResourceIndices.y)].Load4(giOffset));
    float giOcclusion = saturate(g_ToneMapTints.w);
    return saturate(1.0 - (1.0 - saturate(giSample.a)) * giOcclusion);
}

float3 MdaV2ComputeRayGiRawIncident(float2 screenUv)
{
    if ((g_FrameFeatureFlags.y & MDA_GI_FLAG_ENABLED) == 0u || g_AuxResourceIndices.y == MDA_INVALID_RESOURCE || g_AmbientClampParams.w <= 1e-4)
        return float3(0.0, 0.0, 0.0);

    uint gw = max((uint)round(g_ViewportMetrics.x), 1u);
    uint gh = max((uint)round(g_ViewportMetrics.y), 1u);
    uint2 giCoord = uint2(clamp(screenUv * g_ViewportMetrics.xy, float2(0.0, 0.0), float2(gw - 1u, gh - 1u)));
    uint giOffset = (giCoord.y * gw + giCoord.x) * 16u;
    float4 giSample = asfloat(g_RawBuf[NonUniformResourceIndex(g_AuxResourceIndices.y)].Load4(giOffset));
    return max(SanitizeHdr(giSample.rgb), 0.0) * max(g_AmbientClampParams.w, 0.0);
}

float3 MdaV2ComputeRayGiBounce(float2 screenUv, bool isCharacter)
{
    if ((g_FrameFeatureFlags.y & MDA_GI_FLAG_ENABLED) == 0u || g_AuxResourceIndices.y == MDA_INVALID_RESOURCE || g_AmbientClampParams.w <= 1e-4)
        return float3(0.0, 0.0, 0.0);

    uint gw = max((uint)round(g_ViewportMetrics.x), 1u);
    uint gh = max((uint)round(g_ViewportMetrics.y), 1u);
    uint2 giCoord = uint2(clamp(screenUv * g_ViewportMetrics.xy, float2(0.0, 0.0), float2(gw - 1u, gh - 1u)));
    uint giOffset = (giCoord.y * gw + giCoord.x) * 16u;
    float4 giSample = asfloat(g_RawBuf[NonUniformResourceIndex(g_AuxResourceIndices.y)].Load4(giOffset));
    float3 rawBounce = SanitizeHdr(giSample.rgb);
    float giWeight = g_AmbientClampParams.w * 0.85;
    float3 scaledBounce = rawBounce * giWeight;
    float bouncePeak = max(scaledBounce.r, max(scaledBounce.g, scaledBounce.b));
    float maxBounce = isCharacter ? 0.65 : 0.55;
    if (bouncePeak > 1e-5)
        scaledBounce *= ((bouncePeak * maxBounce) / (bouncePeak + maxBounce)) / bouncePeak;
    return max(scaledBounce, 0.0);
}

// Controllable PMX Material.Ambient convergence with dark-scene readability floor.
float3 MdaV2ResolveAmbientBase(DrawConstantsData mat, float3 lowFreqAmbient, bool isStage)
{
    float darkFloor = g_PrimaryLightColorAndFloor.w;
    uint mflags = mat.MaterialMeta.z;
    bool isPhysicalStage = (mflags & MDA_MAT_PHYSICAL_STAGE) != 0u;
    bool useSceneLighting = (mflags & MDA_MAT_USE_SCENE_LIGHTING) != 0u;
    if (useSceneLighting)
    {
        return max(lowFreqAmbient, 0.0);
    }
    if (isStage && isPhysicalStage)
    {
        // Physical stages strictly obey scene lighting & ambient.
        return max(lowFreqAmbient, float3(darkFloor * 0.25, darkFloor * 0.25, darkFloor * 0.25));
    }

    float convergence = saturate(mat.AmbientAndConvergence.w);
    float3 pmxAmbient = max(mat.AmbientAndConvergence.rgb, 0.0);
    if (isStage)
    {
        // Non-physical PMX stage/prop: preserve authored PMX ambient blended with lowFreqAmbient via AmbientFloorConvergence.
        float3 blended = lerp(pmxAmbient, lowFreqAmbient, convergence);
        return max(blended, max(lowFreqAmbient, float3(darkFloor * 0.25, darkFloor * 0.25, darkFloor * 0.25)));
    }

    // Converge PMX fixed ambient toward the actual scene low-frequency ambient while honoring dark-scene floor.
    float ambFeedbackScale = (mat.LightReceiverMeta.z != 0u) ? clamp(asfloat(mat.LightReceiverMeta.z), 0.0, 4.0) : 1.0;
    float3 sceneFloor = max(lowFreqAmbient * ambFeedbackScale, float3(darkFloor, darkFloor, darkFloor));
    return lerp(pmxAmbient, sceneFloor, convergence);
}

struct MdaV2GiContext
{
    float  AoFactor;
    float3 LowFreqAmbient;
    float3 AmbientBase;
    float3 RayGiBounce;
    float3 RayGiRawIncident;
    bool   AdditiveGi;
    bool   PreserveGiBands;
};

// Resolves low-frequency scene ambient, RayGI AO occlusion, and RayGI bounce inputs shared across BasePass and all V2 plugins.
// RayGI indirect bounce & occlusion apply strictly to opaque receivers (never translucent surfaces).
MdaV2GiContext MdaV2BeginRayGiAmbient(
    DrawConstantsData mat,
    float3 shadingN,
    float2 screenUv,
    bool isCharacter,
    bool isStage,
    uint matFlags)
{
    MdaV2GiContext ctx;
    bool isTranslucent = (matFlags & MDA_MAT_IS_TRANSLUCENT) != 0u;
    ctx.AoFactor = isTranslucent ? 1.0 : MdaV2ComputeRayGiOcclusionFactor(screenUv);
    bool skyCharacter = MdaV2SkyCharacter(matFlags);
    float3 lowFreqAmbient = MdaV2ComputeLowFrequencyAmbient(shadingN, isCharacter, skyCharacter);
    if ((matFlags & MDA_MAT_USE_SCENE_LIGHTING) != 0u && !MdaV2ReceivesSky(skyCharacter))
    {
        float explicitEnv = skyCharacter
            ? max(g_CharacterAmbient.w, 0.0)
            : ((g_FrameFeatureFlags.x & MDA_FRAME_FLAG_HAS_ENV_FILL) != 0u ? max(g_SkyGroundAndIntensity.w, 0.0) : 0.0);
        lowFreqAmbient = float3(explicitEnv, explicitEnv, explicitEnv);
    }
    ctx.RayGiBounce = isTranslucent ? float3(0.0, 0.0, 0.0) : MdaV2ComputeRayGiBounce(screenUv, isCharacter);
    ctx.RayGiRawIncident = isTranslucent ? float3(0.0, 0.0, 0.0) : MdaV2ComputeRayGiRawIncident(screenUv);
    ctx.AmbientBase = MdaV2ResolveAmbientBase(mat, lowFreqAmbient, isStage) * ctx.AoFactor;
    ctx.LowFreqAmbient = lowFreqAmbient * ctx.AoFactor;
    ctx.AdditiveGi = (g_FrameFeatureFlags.y & MDA_GI_FLAG_ADDITIVE) != 0u;
    ctx.PreserveGiBands = ((matFlags & MDA_MAT_PRESERVE_GI_BANDS) != 0u)
        || (((g_FrameFeatureFlags.y & MDA_GI_FLAG_PRESERVE_BANDS) != 0u) && (matFlags & MDA_MAT_FORCE_CONTINUOUS_GI) == 0u);
    return ctx;
}

float3 MdaV2ComputeStageRayGiBounce(MdaV2GiContext gi, float3 albedo, float3 directRamp)
{
    if (gi.AdditiveGi)
        return gi.RayGiBounce * 0.35;
    if (gi.PreserveGiBands)
    {
        float bandFill = floor(saturate(LuminanceRec709(gi.RayGiRawIncident)) * 4.0 + 0.5) * 0.0625;
        return albedo * max(1.0 - directRamp, 0.0) * bandFill;
    }
    return albedo * max(1.0 - directRamp, 0.0) * saturate(gi.RayGiRawIncident);
}

float3 MdaV2ApplyCharacterRayGiAndAo(
    DrawConstantsData mat,
    MdaV2GiContext gi,
    float3 albedo,
    float3 directColor,
    float3 litLight,
    float3 toonFactor)
{
    float3 charGi;
    if (gi.AdditiveGi)
    {
        charGi = gi.RayGiBounce * 0.35;
    }
    else
    {
        float3 paletteHeadroom = max(albedo * litLight - directColor, 0.0) * saturate((1.0 - toonFactor) * 1000.0);
        if (gi.PreserveGiBands)
        {
            float bandFill = floor(saturate(LuminanceRec709(gi.RayGiRawIncident)) * 4.0 + 0.5) * 0.0625;
            charGi = paletteHeadroom * bandFill;
        }
        else
        {
            charGi = paletteHeadroom * saturate(gi.RayGiRawIncident);
        }
    }
    float3 result = directColor + charGi;
    if (gi.AoFactor < 0.999)
    {
        float3 pmxAmbient = max(mat.AmbientAndConvergence.rgb, 0.0);
        float ambLuma = LuminanceRec709(pmxAmbient);
        if (ambLuma > 1e-5)
        {
            float ambShare = saturate(ambLuma / max(ambLuma + LuminanceRec709(albedo) * 0.2, 1e-4));
            result *= lerp(1.0, gi.AoFactor, ambShare);
        }
    }
    return result;
}

float3 MdaV2ComputeNativePaletteBudget(
    DrawConstantsData mat,
    uint matFlags,
    float3 albedo,
    float3 litLight,
    float3 directColor,
    float3 toonFactor)
{
    float3 nativePaletteBudget = float3(-1.0, -1.0, -1.0);
    if ((matFlags & MDA_MAT_PRESERVE_DIRECT_LIGHT_PALETTE) != 0u
        && (matFlags & MDA_MAT_USE_SCENE_LIGHTING) == 0u
        && g_PrimaryLightDirAndStrength.w > 1e-5)
    {
        float3 litEndpoint = albedo * litLight;
        bool validPaletteDomain = (matFlags & MDA_MAT_OUT_OF_DOMAIN_PALETTE) == 0u
            && all(toonFactor >= -1e-4)
            && all(toonFactor <= 1.0001)
            && all(albedo >= 0.0)
            && all(mat.BaseColor.rgb >= 0.0)
            && all(mat.DiffuseMulFactor.rgb >= 0.0)
            && all(mat.DiffuseAddFactor.rgb >= 0.0)
            && all(mat.ToonMulFactor.rgb >= 0.0)
            && all(mat.ToonAddFactor.rgb >= 0.0)
            && all(directColor >= 0.0)
            && all(directColor <= litEndpoint + 1e-4);
        if (validPaletteDomain)
            nativePaletteBudget = max(litEndpoint - directColor, 0.0);
    }
    return nativePaletteBudget;
}

uint MdaV2NativePointFace(float3 fromLight)
{
    float3 a = abs(fromLight);
    if (a.x >= a.y && a.x >= a.z) return fromLight.x >= 0.0 ? 0u : 1u;
    if (a.y >= a.z) return fromLight.y >= 0.0 ? 2u : 3u;
    return fromLight.z >= 0.0 ? 4u : 5u;
}

struct MdaV2NativeReceiver
{
    float3 Position;
    float3 Dx;
    float3 Dy;
};

MdaV2NativeReceiver MdaV2NativeReceiverAt(float3 worldPos)
{
    MdaV2NativeReceiver receiver = (MdaV2NativeReceiver)0;
    receiver.Position = worldPos;
    return receiver;
}

float MdaV2EvaluateNativeLightShadow(NativeLightGpu light, uint kind, MdaV2NativeReceiver receiver, float3 worldNormal, bool receiveShadows)
{
    if (!receiveShadows || light.ShadowMeta.x < -0.5 || g_NativeShadowMeta.x == MDA_INVALID_RESOURCE || g_NativeShadowMeta.y == MDA_INVALID_RESOURCE || g_NativeShadowMeta.z == 0u)
        return 1.0;

    float3 worldPos = receiver.Position;
    uint face = (kind == 1u || kind == 3u) ? MdaV2NativePointFace(worldPos - light.PositionAndKind.xyz) : 0u;
    uint matrixIdx = (uint)round(light.ShadowMeta.x) + face;
    float4x4 lightVp = LoadBindlessMatrix4x4(g_NativeShadowMeta.y, matrixIdx);
    float bias = max(light.ShadowMeta.z, 0.0);
    float4 clipPos = mul(float4(worldPos + worldNormal * bias, 1.0), lightVp);
    if (clipPos.w <= 1e-6)
        return 1.0;

    float3 q = clipPos.xyz / clipPos.w;
    float2 uv = float2(0.5 + 0.5 * q.x, 0.5 - 0.5 * q.y);
    if (any(uv < 0.0) || any(uv > 1.0) || q.z < 0.0 || q.z > 1.0)
        return 1.0;

    bool isArea = (kind == 3u);
    int tileSize = isArea ? 256 : 512;
    uint atlasTile = (uint)round(light.ShadowMeta.y) + face;
    uint columns = max(g_NativeShadowMeta.z, 1u);
    int2 origin = int2((int)(atlasTile % columns), (int)(atlasTile / columns)) * 512;
    if (isArea)
    {
        uint sampleIdx = (uint)round(light.ShadowMeta.w);
        origin += int2((int)(sampleIdx & 1u), (int)(sampleIdx >> 1u)) * tileSize;
    }

    // Bilinearly interpolate the 3x3 comparison footprint. A single integer
    // origin caused visible stair steps as the receiver moved across atlas texels.
    float2 texel = uv * (float)tileSize - 0.5;
    // Reproject each tap onto the receiving triangle. Using center depth
    // across a sloped surface makes a stationary lamp draw moving stripes.
    float2 slope = MdaV2ComputeReceiverPlaneDepthGradient(q, receiver.Dx, receiver.Dy, lightVp) / (float)tileSize;
    float maxBias = max(8.0 * (1.0 - q.z) / (float)tileSize, 2e-5);
    int2 pixel = (int2)floor(texel);
    float2 f = frac(texel);
    float vis = 0.0;
    [unroll]
    for (int oy = -1; oy <= 2; oy++)
    {
        float wy = oy == -1 ? 1.0 - f.y : (oy == 2 ? f.y : 1.0);
        [unroll]
        for (int ox = -1; ox <= 2; ox++)
        {
            float wx = ox == -1 ? 1.0 - f.x : (ox == 2 ? f.x : 1.0);
            int2 local = clamp(pixel + int2(ox, oy), int2(0, 0), int2(tileSize - 1, tileSize - 1));
            float storedDepth = LoadBindlessDepth(g_NativeShadowMeta.x, origin + local);
            float offset = clamp(dot(slope, float2(local) - texel), -maxBias, maxBias);
            vis += (q.z + offset - 0.00002 <= storedDepth) ? wx * wy : 0.0;
        }
    }
    return vis / 9.0;
}

// Plugin entry points without precomputed derivatives retain their original depth bias.
float MdaV2EvaluateNativeLightShadow(NativeLightGpu light, uint kind, float3 worldPos, float3 worldNormal, bool receiveShadows)
{
    return MdaV2EvaluateNativeLightShadow(light, kind, MdaV2NativeReceiverAt(worldPos), worldNormal, receiveShadows);
}

// Use identical light geometry, range and cone falloff for the cel and glossy lobes.
float MdaV2NativeLightAttenuation(NativeLightGpu light, uint kind, float3 worldPos, out float3 L)
{
    float3 lightDir = SafeNormalize(light.DirectionAndRange.xyz, float3(0.0, -1.0, 0.0));
    float atten = 1.0;
    if (kind == 0u) // Directional
    {
        L = -lightDir;
    }
    else // Point (1), Spot (2), Area sample (3)
    {
        float3 toLight = light.PositionAndKind.xyz - worldPos;
        float distSq = dot(toLight, toLight);
        L = distSq > 1e-8 ? (toLight * rsqrt(distSq)) : -lightDir;
        float range = max(light.DirectionAndRange.w, 0.01);
        float t = saturate(1.0 - distSq / max(range * range, 1e-6));
        atten = t * t;

        if (kind == 2u) // Spot
        {
            float outerCos = light.ConeAndFlags.y;
            float angular = saturate((dot(-L, lightDir) - outerCos) / max(light.ConeAndFlags.x - outerCos, 1e-5));
            atten *= angular * angular;
        }
        else if (kind == 3u) // One-sided Area emitter sample
        {
            atten *= saturate(dot(-L, lightDir));
        }
    }

    return atten;
}

// Keep the chromaticity of a light when a single diffuse channel runs out
// of room. Clamping RGB independently turns pastel key lights white.
float3 MdaV2FitLightToBudget(float3 light, float3 budget)
{
    float scale = 1.0;
    if (light.r > 1e-6) scale = min(scale, budget.r / light.r);
    if (light.g > 1e-6) scale = min(scale, budget.g / light.g);
    if (light.b > 1e-6) scale = min(scale, budget.b / light.b);
    return light * saturate(scale);
}

// Match the default ModernV2LightingFeedbackOptions.MultiLightMaxContribution.
static const float MDA_DEFAULT_AUTO_LIGHT_BUDGET = 0.85;

// SceneLightingSnapshot.MaxActiveLights and NativeAreaLight.Samples.
static const uint MDA_MAX_LOGICAL_LIGHTS = 32u;
static const uint MDA_MAX_LIGHT_SAMPLES = MDA_MAX_LOGICAL_LIGHTS * 4u;

// Single-owner match weight for Additional Native Lights. Explicit receiver links get 1.0;
// auto-character links are scaled by StageLightResponse and gated by MultiLightMaxContribution.
float MdaV2ResolveNativeLightMatchWeight(DrawConstantsData mat, NativeLightGpu light, bool isStage, out bool explicitMatch)
{
    uint lightBit = 1u << min((uint)round(max(light.ConeAndFlags.z, 0.0)), MDA_MAX_LOGICAL_LIGHTS - 1u);
    explicitMatch = (mat.LightReceiverMeta.x & lightBit) != 0u;
    if (explicitMatch)
        return 1.0;
    float stageResponse = max(mat.ReactiveAndPolicy.z, 0.0);
    float maxAuto = max(g_LightingFeedback2.z, 0.0);
    if (isStage || (mat.LightReceiverMeta.y & lightBit) == 0u || stageResponse <= 0.0 || maxAuto <= 0.0)
        return 0.0;
    return stageResponse * saturate(maxAuto / MDA_DEFAULT_AUTO_LIGHT_BUDGET);
}

// Keep automatic lights separate until a single scale can be applied to all their
// lobes and directional moments. Explicit links never consume this budget.
struct MdaV2NativeLightSum
{
    float3 Diffuse;
    float3 Specular;
    float3 Incident;
    float3 Direction;
    float3 Indirect;
    float3 Nearby;
    float3 RoomIncident;
    float3 RoomDirection;
};

struct MdaV2NativeFeedback
{
    float3 Specular;
    float3 Incident;
    float3 Direction;
    float3 RoomIncident;
    float3 RoomDirection;
    float3 Bounce;
};

void MdaV2AccumulateLight(inout MdaV2NativeLightSum sum, float3 diffuse, float3 specular,
    float3 incident, float3 L, bool roomLamp)
{
    float3 direction = L * LuminanceRec709(incident);
    sum.Diffuse += diffuse;
    sum.Specular += specular;
    sum.Incident += incident;
    sum.Direction += direction;
    if (roomLamp)
    {
        sum.RoomIncident += incident;
        sum.RoomDirection += direction;
    }
}

// The response and the incident estimate describe the same light. Bound both
// without charging that light twice or changing its dominant direction.
float MdaV2AutoLightBudgetScale(float3 response, float3 incident, bool facial)
{
    float limit = g_LightingFeedback2.z * (facial ? 0.35 : 1.0);
    float energy = max(LuminanceRec709(response), LuminanceRec709(incident));
    return energy > limit ? limit / energy : 1.0;
}

float3 MdaV2RoomBounce(float3 indirect, float3 nearby)
{
    float indirectLuma = LuminanceRec709(indirect);
    float nearbyLuma = LuminanceRec709(nearby);
    float3 cleanIndirect = lerp(indirect, nearby * (indirectLuma / max(nearbyLuma, 1e-5)),
        0.94 * smoothstep(1e-5, 1e-4, nearbyLuma));
    return cleanIndirect / (3.0 + indirectLuma);
}

// M4 Toon Multi-Light Banding + Clamp for extra Native Scene Lights (never corrupting FaceSDF!).
float3 MdaV2EvaluateAdditionalNativeLights(
    DrawConstantsData mat,
    MdaV2NativeReceiver receiver,
    float3 worldNormal,
    float3 baseAlbedo,
    bool   isFaceOrSdf,
    bool   isStage,
    float3 paletteHeadroomBudget,
    MdaV2PbrSurface surface,
    float feedbackWeight,
    out MdaV2NativeFeedback feedback)
{
    bool collectFeedback = feedbackWeight > 0.0;
    float3 worldPos = receiver.Position;
    feedback = (MdaV2NativeFeedback)0;
    uint lightCount = g_AuxResourceIndices.w;
    uint bufIdx = g_AuxResourceIndices.z;
    if (lightCount == 0u || bufIdx == MDA_INVALID_RESOURCE)
        return float3(0.0, 0.0, 0.0);

    float stageResponse = max(mat.ReactiveAndPolicy.z, 0.0);
    float maxContrib = max(g_LightingFeedback2.z, 0.0);
    if (mat.LightReceiverMeta.x == 0u && (isStage || mat.LightReceiverMeta.y == 0u || stageResponse <= 0.0 || maxContrib <= 0.0))
        return float3(0.0, 0.0, 0.0);

    uint mflags = mat.MaterialMeta.z;
    bool isPhysicalStage = (mflags & MDA_MAT_PHYSICAL_STAGE) != 0u;
    bool useSceneLighting = (mflags & MDA_MAT_USE_SCENE_LIGHTING) != 0u;
    bool hasPmxToon = (mflags & MDA_MAT_USE_PMX_TOON_RAMP) != 0u;

    float bands = max(g_LightingFeedback2.y, 1.0);
    bool useBanding = bands >= 1.5 && !isStage && !isFaceOrSdf && !useSceneLighting;

    // In raster-only physical rooms estimate subtle low-frequency indirect light from local lamps.
    // Keep falloff localized so distant lights never flood dark tunnels with uniform gray fog.
    float roomResponse = (g_FrameFeatureFlags.x & MDA_FRAME_FLAG_HAS_PHYSICAL_STAGE) != 0u && (!isStage || isPhysicalStage)
        && !MdaV2ReceivesSky(MdaV2SkyCharacter(mflags)) && (g_FrameFeatureFlags.y & MDA_GI_FLAG_ENABLED) == 0u ? g_PbrIblParams.w : 0.0;
    bool roomBounce = roomResponse > 0.0;
    MdaV2NativeLightSum linked = (MdaV2NativeLightSum)0;
    MdaV2NativeLightSum automatic = (MdaV2NativeLightSum)0;
    uint clampedCount = min(lightCount, MDA_MAX_LIGHT_SAMPLES);

    for (uint i = 0u; i < clampedCount; i++)
    {
        NativeLightGpu light = LoadNativeLight(bufIdx, i);
        uint kind = (uint)round(light.PositionAndKind.w);
        float intensity = light.ColorAndIntensity.w;
        if (isnan(intensity) || isinf(intensity) || intensity <= 1e-5)
            continue;

        bool explicitMatch;
        float matchWeight = MdaV2ResolveNativeLightMatchWeight(mat, light, isStage, explicitMatch);
        if (matchWeight <= 0.0)
            continue;

        float keyWeight = 1.0;
        bool roomLamp = roomBounce && kind != 0u;
        if (roomLamp && (collectFeedback || isStage))
        {
            float3 offset = worldPos - light.PositionAndKind.xyz;
            float range = max(light.DirectionAndRange.w, 0.01);
            float distanceRatio = dot(offset, offset) / (range * range);
            float falloff = (1.0 - smoothstep(1.5, 5.0, distanceRatio)) / (1.0 + 1.2 * distanceRatio);
            float proximity = rcp(1.0 + 18.0 * distanceRatio);
            keyWeight = 10.0 * proximity * proximity * proximity;
            float flux = kind == 2u ? saturate(1.0 - light.ConeAndFlags.y) : 1.0;
            float3 reflected = max(light.ColorAndIntensity.rgb, 0.0) * (intensity * flux * falloff * matchWeight);
            if (explicitMatch)
            {
                linked.Indirect += reflected;
                linked.Nearby += reflected * keyWeight;
            }
            else
            {
                automatic.Indirect += reflected;
                automatic.Nearby += reflected * keyWeight;
            }
        }

        float3 L;
        float atten = MdaV2NativeLightAttenuation(light, kind, worldPos, L);
        if (atten <= 1e-5)
            continue;

        float ndotl;
        if (isFaceOrSdf)
        {
            ndotl = saturate(dot(worldNormal, L) * 0.5 + 0.5);
            atten *= 0.45;
        }
        else if (!isPhysicalStage && (useSceneLighting || !hasPmxToon))
        {
            float cosine = saturate(dot(worldNormal, L));
            ndotl = lerp(saturate(cosine * 3.0), cosine, roomLamp ? roomResponse : 0.0);
        }
        else
        {
            ndotl = saturate(dot(worldNormal, L));
        }

        if (useBanding)
        {
            float scaled = ndotl * bands;
            float bandIdx = floor(scaled);
            float fracPart = smoothstep(0.32, 0.68, frac(scaled));
            ndotl = saturate((bandIdx + fracPart) / bands);
        }

        float shadowVis = MdaV2EvaluateNativeLightShadow(light, kind, receiver, worldNormal, true);
        float3 lightColor = max(light.ColorAndIntensity.rgb, 0.0);
        float power = intensity * atten * shadowVis * matchWeight;
        float3 diffuse = lightColor * (power * ndotl);
        if (!all(isfinite(diffuse)))
            continue;

        float3 incident = collectFeedback
            ? lightColor * (power * (roomLamp ? keyWeight : saturate(dot(worldNormal, L)))) : 0.0;
        float3 spec = MdaV2EvaluateNativeLightPbrSpecular(surface, worldNormal, L, lightColor,
            power * (explicitMatch ? 1.0 : 0.65));
        if (explicitMatch)
            MdaV2AccumulateLight(linked, diffuse, spec, incident, L, roomLamp);
        else
            MdaV2AccumulateLight(automatic, diffuse, spec, incident, L, roomLamp);
    }

    // Direction and nearby are moments of incident and indirect respectively. Apply
    // the same scale, without charging those moments a second time.
    float scale = MdaV2AutoLightBudgetScale(automatic.Diffuse + automatic.Specular * feedbackWeight,
        (automatic.Incident + automatic.Indirect) * feedbackWeight, isFaceOrSdf);
    feedback.Incident = linked.Incident + automatic.Incident * scale;
    feedback.Direction = linked.Direction + automatic.Direction * scale;
    feedback.RoomIncident = linked.RoomIncident + automatic.RoomIncident * scale;
    feedback.RoomDirection = linked.RoomDirection + automatic.RoomDirection * scale;
    feedback.Specular = SanitizeHdr(linked.Specular + ClampSaturationAndBrightness(automatic.Specular * scale, maxContrib, 1.0));
    bool preservePalette = ((mflags & MDA_MAT_PRESERVE_DIRECT_LIGHT_PALETTE) != 0u)
        && !isStage && !useSceneLighting
        && paletteHeadroomBudget.x >= 0.0;
    float3 result = float3(0.0, 0.0, 0.0);
    if (roomBounce)
    {
        feedback.Bounce = MdaV2RoomBounce(linked.Indirect + automatic.Indirect * scale,
            linked.Nearby + automatic.Nearby * scale);
        if (isStage)
        {
            // Keep floor contrast clean without blowing out while letting opposite walls receive subtle local lamp bounce.
            float hemi = lerp(0.55, 0.12, saturate(worldNormal.y * 0.5 + 0.5));
            result += baseAlbedo * feedback.Bounce * (hemi * roomResponse);
        }
    }
    if (any(automatic.Diffuse > 0.0))
    {
        float maxLightSat = min(saturate(g_AmbientClampParams.y), isFaceOrSdf ? 0.30 : 0.50);
        float3 clampedAuto = ClampSaturationAndBrightness(automatic.Diffuse * scale, maxContrib, maxLightSat);
        result += baseAlbedo * clampedAuto;
    }
    if (any(linked.Diffuse > 0.0))
    {
        float3 explicitContrib = baseAlbedo * linked.Diffuse;
        if (isStage && isPhysicalStage)
        {
            explicitContrib *= 0.42;
            float stagePeak = max(explicitContrib.r, max(explicitContrib.g, explicitContrib.b));
            if (stagePeak > 0.95)
            {
                float excess = stagePeak - 0.95;
                float compressed = 0.95 + (excess * 0.50) / (excess + 0.50);
                explicitContrib *= compressed / stagePeak;
            }
            explicitContrib = lerp(baseAlbedo * linked.Diffuse, explicitContrib, g_PbrIblParams.w);
        }
        else if (!isStage && !useSceneLighting && !preservePalette)
        {
            float peak = max(explicitContrib.r, max(explicitContrib.g, explicitContrib.b));
            if (peak > 0.60)
            {
                float excess = peak - 0.60;
                float compressed = 0.60 + (excess * 1.40) / (excess + 1.40);
                explicitContrib *= compressed / peak;
            }
        }
        result += explicitContrib;
    }
    if (preservePalette && all(isfinite(result)))
        result = MdaV2FitLightToBudget(result, paletteHeadroomBudget);
    return result;
}

// Preserve the plugin surface API; unused moments fold away at compile time.
float3 MdaV2EvaluateAdditionalNativeLights(
    DrawConstantsData mat, float3 worldPos, float3 worldNormal, float3 baseAlbedo,
    bool isFaceOrSdf, bool isStage, float3 paletteHeadroomBudget = float3(-1.0, -1.0, -1.0))
{
    MdaV2NativeFeedback feedback;
    return MdaV2EvaluateAdditionalNativeLights(mat, MdaV2NativeReceiverAt(worldPos), worldNormal, baseAlbedo,
        isFaceOrSdf, isStage, paletteHeadroomBudget, (MdaV2PbrSurface)0, 0.0, feedback);
}

#endif
