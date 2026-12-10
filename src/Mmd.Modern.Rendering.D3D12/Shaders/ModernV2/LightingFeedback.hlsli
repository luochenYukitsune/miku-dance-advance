#ifndef MDA_MODERN_V2_LIGHTING_FEEDBACK_HLSLI
#define MDA_MODERN_V2_LIGHTING_FEEDBACK_HLSLI

#include "Common.hlsli"

// M4 Scene Lighting Feedback for Anime Characters:
// 1. Controllable PMX Material.Ambient convergence + dark-scene floor (prevents dead-white characters in dark rooms).
// 2. OpenLit / UTS3-style low-frequency chromatic ambient tint from Sky & RayGI with brightness/saturation Clamp.
//    NEVER introduces realistic mirror/glossy IBL specular reflections on characters!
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

float3 MdaV2ComputeLowFrequencyAmbient(float3 worldNormal, float2 screenUv, bool isCharacter)
{
    bool allowSkyAmbient = !isCharacter || ((g_FrameFeatureFlags.x & 2u) != 0u);
    // Base chromatic ambient tint precomputed on CPU from Sky/Environment/Scene Lighting.
    float3 skyUpper = allowSkyAmbient ? g_AmbientTintAndStrength.rgb : float3(0.24, 0.27, 0.34);
    float3 skyLower = allowSkyAmbient ? g_SkyGroundAndIntensity.rgb : float3(0.14, 0.13, 0.16);
    float tintStrength = allowSkyAmbient ? g_AmbientTintAndStrength.w : 0.0;

    float hemi = saturate(worldNormal.y * 0.5 + 0.5);
    float3 envAmbient = lerp(skyLower, skyUpper, hemi);

    // Sample low-frequency irradiance cubemap when sky environment is active (diffuse irradiance ONLY — zero specular IBL!).
    if (allowSkyAmbient && g_FrameFeatureFlags.x != 0u && (g_FrameFeatureFlags.x & 1u) != 0u && g_GlobalTexIndices.z != MDA_INVALID_RESOURCE)
    {
        // OpenLit-style averaged low-frequency irradiance blend (worldNormal + gentle zenith bias avoids harsh shadow dips).
        float3 nAvg = SafeNormalize(lerp(worldNormal, float3(0.0, 1.0, 0.0), 0.35), float3(0.0, 1.0, 0.0));
        float3 irr = max(SampleBindlessCubeLevel(g_GlobalTexIndices.z, MDA_SAMPLER_LINEAR_CLAMP, nAvg, 0.0).rgb, 0.0);
        irr *= max(g_SkyGroundAndIntensity.w, 0.0);
        // Preserve outdoor/semi-outdoor readable sky fill floor while inheriting directional cubemap chrominance.
        float3 readableIrr = max(irr, envAmbient * 0.72);
        float irrBlend = saturate(tintStrength) * (isCharacter ? 0.35 : 1.0);
        envAmbient = lerp(envAmbient, readableIrr, irrBlend);
    }

    // Clamp brightness and saturation on characters so neon/HDR scenes tint atmosphere harmoniously without ruining cel palette.
    if (isCharacter)
    {
        float maxBright = max(g_AmbientClampParams.x, 0.1);
        float maxSat = saturate(g_AmbientClampParams.y);
        envAmbient = ClampSaturationAndBrightness(envAmbient, maxBright, maxSat);
    }
    return max(envAmbient, 0.0);
}

float MdaV2ComputeRayGiOcclusionFactor(float2 screenUv)
{
    if (g_FrameFeatureFlags.y == 0u || g_AuxResourceIndices.y == MDA_INVALID_RESOURCE || g_ToneMapTints.w <= 1e-4)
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
    if (g_FrameFeatureFlags.y == 0u || g_AuxResourceIndices.y == MDA_INVALID_RESOURCE || g_AmbientClampParams.w <= 1e-4)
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
    if (g_FrameFeatureFlags.y == 0u || g_AuxResourceIndices.y == MDA_INVALID_RESOURCE || g_AmbientClampParams.w <= 1e-4)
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
    float3 lowFreqAmbient = MdaV2ComputeLowFrequencyAmbient(shadingN, screenUv, isCharacter);
    if ((matFlags & MDA_MAT_USE_SCENE_LIGHTING) != 0u && (g_FrameFeatureFlags.x & 1u) == 0u)
    {
        float explicitEnv = (g_FrameFeatureFlags.x & 4u) != 0u ? max(g_SkyGroundAndIntensity.w, 0.0) : 0.0;
        lowFreqAmbient = float3(explicitEnv, explicitEnv, explicitEnv);
    }
    ctx.RayGiBounce = isTranslucent ? float3(0.0, 0.0, 0.0) : MdaV2ComputeRayGiBounce(screenUv, isCharacter);
    ctx.RayGiRawIncident = isTranslucent ? float3(0.0, 0.0, 0.0) : MdaV2ComputeRayGiRawIncident(screenUv);
    ctx.AmbientBase = MdaV2ResolveAmbientBase(mat, lowFreqAmbient, isStage) * ctx.AoFactor;
    ctx.LowFreqAmbient = lowFreqAmbient * ctx.AoFactor;
    ctx.AdditiveGi = (g_FrameFeatureFlags.y & 2u) != 0u;
    ctx.PreserveGiBands = ((matFlags & MDA_MAT_PRESERVE_GI_BANDS) != 0u)
        || (((g_FrameFeatureFlags.y & 4u) != 0u) && (matFlags & MDA_MAT_FORCE_CONTINUOUS_GI) == 0u);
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

float MdaV2EvaluateNativeLightShadow(NativeLightGpu light, uint kind, float3 worldPos, float3 worldNormal, bool receiveShadows)
{
    if (!receiveShadows || light.ShadowMeta.x < -0.5 || g_NativeShadowMeta.x == MDA_INVALID_RESOURCE || g_NativeShadowMeta.y == MDA_INVALID_RESOURCE || g_NativeShadowMeta.z == 0u)
        return 1.0;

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

    int2 pixel = (int2)(uv * (float)tileSize);
    float vis = 0.0;
    [unroll]
    for (int oy = -1; oy <= 1; oy++)
    {
        [unroll]
        for (int ox = -1; ox <= 1; ox++)
        {
            int2 local = clamp(pixel + int2(ox, oy), int2(0, 0), int2(tileSize - 1, tileSize - 1));
            float storedDepth = LoadBindlessDepth(g_NativeShadowMeta.x, origin + local);
            vis += (q.z - 0.00002 <= storedDepth) ? 1.0 : 0.0;
        }
    }
    return vis / 9.0;
}

// M4 Toon Multi-Light Banding + Clamp for extra Native Scene Lights (never corrupting FaceSDF!).
float3 MdaV2EvaluateAdditionalNativeLights(
    DrawConstantsData mat,
    float3 worldPos,
    float3 worldNormal,
    float3 baseAlbedo,
    bool   isFaceOrSdf,
    bool   isStage,
    float3 paletteHeadroomBudget = float3(-1.0, -1.0, -1.0))
{
    uint lightCount = g_AuxResourceIndices.w;
    uint bufIdx = g_AuxResourceIndices.z;
    if (lightCount == 0u || bufIdx == MDA_INVALID_RESOURCE)
        return float3(0.0, 0.0, 0.0);

    float stageResponse = max(mat.ReactiveAndPolicy.z, 0.0);
    if (mat.LightReceiverMeta.x == 0u && (isStage || mat.LightReceiverMeta.y == 0u || stageResponse <= 1e-4))
        return float3(0.0, 0.0, 0.0);

    uint mflags = mat.MaterialMeta.z;
    bool isPhysicalStage = (mflags & MDA_MAT_PHYSICAL_STAGE) != 0u;
    bool useSceneLighting = (mflags & MDA_MAT_USE_SCENE_LIGHTING) != 0u;
    bool hasPmxToon = (mflags & MDA_MAT_USE_PMX_TOON_RAMP) != 0u;

    float bands = max(g_LightingFeedback2.y, 1.0);
    float maxContrib = max(g_LightingFeedback2.z, 0.0);
    bool useBanding = bands >= 1.5 && !isStage && !isFaceOrSdf && !useSceneLighting;
    bool receiveShadows = true;

    float3 explicitAccum = float3(0.0, 0.0, 0.0);
    float3 autoAccum = float3(0.0, 0.0, 0.0);
    uint clampedCount = min(lightCount, 128u);

    for (uint i = 0u; i < clampedCount; i++)
    {
        NativeLightGpu light = LoadNativeLight(bufIdx, i);
        uint kind = (uint)round(light.PositionAndKind.w);
        float intensity = light.ColorAndIntensity.w;
        if (isnan(intensity) || isinf(intensity) || intensity <= 1e-5)
            continue;

        uint lightBit = 1u << min((uint)round(max(light.ConeAndFlags.z, 0.0)), 31u);
        bool explicitMatch = (mat.LightReceiverMeta.x & lightBit) != 0u;
        bool autoCharMatch = !isStage && ((mat.LightReceiverMeta.y & lightBit) != 0u);
        if (!explicitMatch && !autoCharMatch)
            continue;

        float3 lightDir = SafeNormalize(light.DirectionAndRange.xyz, float3(0.0, -1.0, 0.0));
        float3 L;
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

        if (atten <= 1e-5)
            continue;

        float ndotl;
        if (isFaceOrSdf)
        {
            // Soft wrap-Lambert on faces ensures additional scene lights gently tint the face
            // WITHOUT corrupting the hero primary-light FaceSDF shadow shape!
            ndotl = saturate(dot(worldNormal, L) * 0.5 + 0.5);
            atten *= 0.45;
        }
        else if (!isPhysicalStage && (useSceneLighting || !hasPmxToon))
        {
            // Match V1 NATIVE_LIGHT_RESPONSE (saturate(dot(n, l) * 3)) on non-physical-stage receivers
            // so aim-normalized spot/point lights keep even target brightness across distance.
            ndotl = saturate(dot(worldNormal, L) * 3.0);
        }
        else
        {
            ndotl = saturate(dot(worldNormal, L));
        }

        if (useBanding)
        {
            // Quantize into soft anime cel bands with wide anti-aliased transitions to avoid concentric stair-steps.
            float scaled = ndotl * bands;
            float bandIdx = floor(scaled);
            float fracPart = smoothstep(0.32, 0.68, frac(scaled));
            ndotl = saturate((bandIdx + fracPart) / bands);
        }

        float shadowVis = MdaV2EvaluateNativeLightShadow(light, kind, worldPos, worldNormal, receiveShadows);
        float3 lightColor = max(light.ColorAndIntensity.rgb, 0.0);
        float3 contrib = lightColor * (intensity * atten * ndotl * shadowVis);
        if (all(isfinite(contrib)))
        {
            if (explicitMatch)
                explicitAccum += contrib;
            else
                autoAccum += contrib * stageResponse;
        }
    }

    bool preservePalette = ((mflags & MDA_MAT_PRESERVE_DIRECT_LIGHT_PALETTE) != 0u)
        && !isStage && !useSceneLighting
        && paletteHeadroomBudget.x >= 0.0;
    float3 result = float3(0.0, 0.0, 0.0);
    if (any(autoAccum > 0.0))
    {
        float maxLightSat = min(saturate(g_AmbientClampParams.y), isFaceOrSdf ? 0.30 : 0.50);
        float effectiveMaxContrib = isFaceOrSdf ? maxContrib * 0.35 : maxContrib;
        float3 clampedAuto = ClampSaturationAndBrightness(autoAccum, effectiveMaxContrib, maxLightSat);
        result += baseAlbedo * clampedAuto;
    }
    if (any(explicitAccum > 0.0))
    {
        float3 explicitContrib = baseAlbedo * explicitAccum;
        if (!isStage && !useSceneLighting && !preservePalette)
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
    {
        float3 budget = max(paletteHeadroomBudget, 0.0);
        float scale = 1.0;
        if (result.r > 1e-6) scale = min(scale, budget.r / result.r);
        if (result.g > 1e-6) scale = min(scale, budget.g / result.g);
        if (result.b > 1e-6) scale = min(scale, budget.b / result.b);
        result *= saturate(scale);
    }
    return result;
}

#endif
