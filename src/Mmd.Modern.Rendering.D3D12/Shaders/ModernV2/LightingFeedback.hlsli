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
    // Base chromatic ambient tint precomputed on CPU from Sky/Environment/Scene Lighting.
    float3 skyUpper = g_AmbientTintAndStrength.rgb;
    float3 skyLower = g_SkyGroundAndIntensity.rgb;
    float tintStrength = g_AmbientTintAndStrength.w;

    float hemi = saturate(worldNormal.y * 0.5 + 0.5);
    float3 envAmbient = lerp(skyLower, skyUpper, hemi);

    // Sample low-frequency irradiance cubemap when sky environment is active (diffuse irradiance ONLY — zero specular IBL!).
    if (g_FrameFeatureFlags.x != 0u && g_GlobalTexIndices.z != MDA_INVALID_RESOURCE)
    {
        // OpenLit-style averaged low-frequency irradiance blend (worldNormal + gentle zenith bias avoids harsh shadow dips).
        float3 nAvg = SafeNormalize(lerp(worldNormal, float3(0.0, 1.0, 0.0), 0.35), float3(0.0, 1.0, 0.0));
        float3 irr = max(SampleBindlessCubeLevel(g_GlobalTexIndices.z, MDA_SAMPLER_LINEAR_CLAMP, nAvg, 0.0).rgb, 0.0);
        irr *= max(g_SkyGroundAndIntensity.w, 0.0);
        // Preserve outdoor/semi-outdoor readable sky fill floor while inheriting directional cubemap chrominance.
        float3 readableIrr = max(irr, envAmbient * 0.72);
        envAmbient = lerp(envAmbient, readableIrr, saturate(tintStrength));
    }

    // Integrate chromatic RayGI indirect bounce when active (preserves RGB color hue instead of V1 grayscale collapse!).
    // D3D12RayGiRenderer outputs a flat float4[renderW * renderH] raw buffer (rgb = unscaled linear indirect radiance, a = visibility).
    // Apply hue-preserving soft-shoulder compression so default RayGI strengths (e.g. 4.0) enrich dark bounce without blowing out stage shadows.
    if (g_FrameFeatureFlags.y != 0u && g_AuxResourceIndices.y != MDA_INVALID_RESOURCE && g_AmbientClampParams.w > 1e-4)
    {
        uint gw = max((uint)round(g_ViewportMetrics.x), 1u);
        uint gh = max((uint)round(g_ViewportMetrics.y), 1u);
        uint2 giCoord = uint2(clamp(screenUv * g_ViewportMetrics.xy, float2(0.0, 0.0), float2(gw - 1u, gh - 1u)));
        uint giOffset = (giCoord.y * gw + giCoord.x) * 16u;
        float4 giSample = asfloat(g_RawBuf[NonUniformResourceIndex(g_AuxResourceIndices.y)].Load4(giOffset));
        float giOcclusion = saturate(g_ToneMapTints.w);
        if (giOcclusion > 1e-4)
            envAmbient *= 1.0 - (1.0 - saturate(giSample.a)) * giOcclusion;
        float3 rawBounce = SanitizeHdr(giSample.rgb);
        float giWeight = g_AmbientClampParams.w * (isCharacter ? 0.50 : 0.22);
        float3 scaledBounce = rawBounce * giWeight;
        float bouncePeak = max(scaledBounce.r, max(scaledBounce.g, scaledBounce.b));
        float maxBounce = isCharacter ? 0.55 : 0.32;
        if (bouncePeak > 1e-5)
            scaledBounce *= ((bouncePeak * maxBounce) / (bouncePeak + maxBounce)) / bouncePeak;
        envAmbient += scaledBounce * saturate(tintStrength * 0.85 + 0.35);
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

// Controllable PMX Material.Ambient convergence with dark-scene readability floor.
float3 MdaV2ResolveAmbientBase(DrawConstantsData mat, float3 lowFreqAmbient, bool isStage)
{
    float darkFloor = g_PrimaryLightColorAndFloor.w;
    if (isStage || (mat.MaterialMeta.z & MDA_MAT_USE_SCENE_LIGHTING) != 0u)
    {
        // Stage/Environment materials strictly obey scene lighting & ambient (no self-lit PMX ambient floor).
        return max(lowFreqAmbient, float3(darkFloor * 0.25, darkFloor * 0.25, darkFloor * 0.25));
    }

    float convergence = saturate(mat.AmbientAndConvergence.w);
    float3 pmxAmbient = max(mat.AmbientAndConvergence.rgb, 0.0);
    // Converge PMX fixed ambient toward the actual scene low-frequency ambient while honoring dark-scene floor.
    float ambFeedbackScale = (mat.LightReceiverMeta.z != 0u) ? clamp(asfloat(mat.LightReceiverMeta.z), 0.0, 4.0) : 1.0;
    float3 sceneFloor = max(lowFreqAmbient * ambFeedbackScale, float3(darkFloor, darkFloor, darkFloor));
    return lerp(pmxAmbient, sceneFloor, convergence);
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
    bool   isStage)
{
    uint lightCount = g_AuxResourceIndices.w;
    uint bufIdx = g_AuxResourceIndices.z;
    if (lightCount == 0u || bufIdx == MDA_INVALID_RESOURCE)
        return float3(0.0, 0.0, 0.0);

    float stageResponse = max(mat.ReactiveAndPolicy.z, 0.0);
    if (mat.LightReceiverMeta.x == 0u && (isStage || mat.LightReceiverMeta.y == 0u || stageResponse <= 1e-4))
        return float3(0.0, 0.0, 0.0);

    float bands = max(g_LightingFeedback2.y, 1.0);
    float maxContrib = max(g_LightingFeedback2.z, 0.0);
    bool useBanding = bands >= 1.5 && !isStage && !isFaceOrSdf;
    bool receiveShadows = (mat.MaterialMeta.z & MDA_MAT_RECEIVE_SELF_SHADOW) != 0u;

    float3 accum = float3(0.0, 0.0, 0.0);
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

        float weight = (autoCharMatch && !explicitMatch) ? stageResponse : 1.0;
        float shadowVis = MdaV2EvaluateNativeLightShadow(light, kind, worldPos, worldNormal, receiveShadows);
        float3 lightColor = max(light.ColorAndIntensity.rgb, 0.0);
        float3 contrib = lightColor * (intensity * atten * ndotl * weight * shadowVis);
        if (all(isfinite(contrib)))
            accum += contrib;
    }

    if (!isStage)
    {
        // Clamp extra multi-light sum so bright or strongly tinted stage lights never overwhelm character palette.
        float maxLightSat = min(saturate(g_AmbientClampParams.y), isFaceOrSdf ? 0.30 : 0.50);
        accum = ClampSaturationAndBrightness(accum, maxContrib, maxLightSat);
    }
    return baseAlbedo * accum;
}

#endif
