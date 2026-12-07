#ifndef MDA_STAR_RAIL_V2_COMMON_HLSLI
#define MDA_STAR_RAIL_V2_COMMON_HLSLI

#include "ModernV2/Common.hlsli"
#include "ModernV2/SurfaceContract.hlsli"
#include "ModernV2/MaterialCommon.hlsli"
#include "ModernV2/ShadowSampling.hlsli"
#include "ModernV2/LightingFeedback.hlsli"

float3 StarRailV2SafeNormalize(float3 value, float3 fallback)
{
    float lenSq = dot(value, value);
    return (lenSq > 1e-12 && all(isfinite(value))) ? value * rsqrt(lenSq) : fallback;
}

uint StarRailV2GetPluginTexIdx(DrawConstantsData drawData, uint slotIndex)
{
    if (slotIndex == 0u) return drawData.PluginTexIndices0.x;
    if (slotIndex == 1u) return drawData.PluginTexIndices0.y;
    if (slotIndex == 2u) return drawData.PluginTexIndices0.z;
    if (slotIndex == 3u) return drawData.PluginTexIndices0.w;
    if (slotIndex == 4u) return drawData.PluginTexIndices1.x;
    if (slotIndex == 5u) return drawData.PluginTexIndices1.y;
    if (slotIndex == 6u) return drawData.PluginTexIndices1.z;
    if (slotIndex == 7u) return drawData.PluginTexIndices1.w;
    return MDA_INVALID_RESOURCE;
}

float4 StarRailV2SamplePluginLevel(DrawConstantsData drawData, uint slotIndex, uint samplerIdx, float2 uv, float4 fallbackColor)
{
    uint texIdx = StarRailV2GetPluginTexIdx(drawData, slotIndex);
    if (texIdx == MDA_INVALID_RESOURCE)
        return fallbackColor;
    return SampleBindless2DLevel(texIdx, samplerIdx, uv, 0.0);
}

float3 StarRailV2SampleClosestClamp(DrawConstantsData drawData, uint slotIndex, float2 uv, bool decodeSrgb, float3 fallbackColor)
{
    uint texIdx = StarRailV2GetPluginTexIdx(drawData, slotIndex);
    if (texIdx == MDA_INVALID_RESOURCE)
        return fallbackColor;
    uint width = 1u;
    uint height = 1u;
    g_Tex2D[NonUniformResourceIndex(texIdx)].GetDimensions(width, height);
    width = max(width, 1u);
    height = max(height, 1u);
    int2 pixel = min((int2)floor(saturate(uv) * float2(width, height)), int2((int)width - 1, (int)height - 1));
    float3 rgb = LoadBindless2D(texIdx, pixel).rgb;
    return decodeSrgb ? SrgbToLinearExact(rgb) : max(rgb, 0.0);
}

void StarRailV2CameraBasis(out float3 camRight, out float3 camUp, out float3 camForward, out float3 camBackward, out bool isOrtho)
{
    camRight = StarRailV2SafeNormalize(float3(g_View._11, g_View._21, g_View._31), float3(1.0, 0.0, 0.0));
    camUp = StarRailV2SafeNormalize(float3(g_View._12, g_View._22, g_View._32), float3(0.0, 1.0, 0.0));
    camForward = StarRailV2SafeNormalize(g_CameraForwardAndNear.xyz, float3(0.0, 0.0, 1.0));
    camBackward = -camForward;
    isOrtho = g_CameraEyeAndOrtho.w > 0.5;
}

// Clean screen-space cotangent normal mapping (precomputed-derivative overload: callers hoist ddx/ddy BEFORE clip/discard and branches).
float3 StarRailV2PerturbNormal(float3 geoNormal, float2 normalRg, float strength, float3 dp1, float3 dp2, float2 duv1, float2 duv2)
{
    if (strength <= 1e-4)
        return geoNormal;

    float3 dp2perp = cross(dp2, geoNormal);
    float3 dp1perp = cross(geoNormal, dp1);
    float3 tangent = dp2perp * duv1.x + dp1perp * duv2.x;
    float3 bitangent = dp2perp * duv1.y + dp1perp * duv2.y;
    float invMax = max(dot(tangent, tangent), dot(bitangent, bitangent));
    if (invMax <= 1e-12 || !isfinite(invMax))
        return geoNormal;

    float scale = rsqrt(invMax);
    tangent *= scale;
    bitangent *= scale;

    float2 xy = normalRg * 2.0 - 1.0;
    float z = sqrt(max(1.0 - dot(xy, xy), 0.0));
    float3 perturbed = StarRailV2SafeNormalize(tangent * xy.x + bitangent * xy.y + geoNormal * z, geoNormal);
    return StarRailV2SafeNormalize(lerp(geoNormal, perturbed, saturate(strength)), geoNormal);
}

// Legacy overload computing derivatives directly (callers must invoke in non-divergent flow).
float3 StarRailV2PerturbNormal(float3 worldPos, float3 geoNormal, float2 uv, float2 normalRg, float strength)
{
    float3 dp1 = ddx(worldPos);
    float3 dp2 = ddy(worldPos);
    float2 duv1 = ddx(uv);
    float2 duv2 = ddy(uv);
    return StarRailV2PerturbNormal(geoNormal, normalRg, strength, dp1, dp2, duv1, duv2);
}

float StarRailV2ClipAndResolveAlpha(DrawConstantsData drawData, float alpha, uint matFlags)
{
    float cutoff = drawData.EmissionAndCutoff.w;
    if ((matFlags & MDA_MAT_IS_TRANSLUCENT) == 0u)
    {
        float effectiveCutoff = ((matFlags & MDA_MAT_IS_ALPHA_TEST) != 0u || cutoff > 0.0) ? max(cutoff, 0.004) : 0.004;
        clip(alpha - effectiveCutoff);
    }
    else if (alpha <= 0.001)
    {
        discard;
    }
    return saturate(alpha);
}

float StarRailV2LightResponse(float ndotl, float visibility, float threshold, float transitionWidth, float normalWeight, float shadowWeight)
{
    float halfLambert = saturate(ndotl * 0.5 + 0.5);
    float band;
    if (transitionWidth <= 1e-5)
    {
        band = halfLambert >= threshold ? 1.0 : 0.0;
    }
    else
    {
        float lower = threshold - transitionWidth;
        float t = saturate((halfLambert - lower) / transitionWidth);
        band = t * t * (3.0 - 2.0 * t);
    }
    band = lerp(1.0, band, saturate(normalWeight));
    float vis = lerp(1.0, visibility, saturate(shadowWeight));
    return band * vis;
}

float StarRailV2EvalPrimaryShadow(
    MdaV2SurfaceInput sIn,
    DrawConstantsData drawData,
    float3 geoN,
    float3 shadingN,
    float3 lightDir,
    bool isFace,
    bool isEye,
    bool isStage,
    float3 worldDx,
    float3 worldDy,
    out float hairOnFaceVis)
{
    hairOnFaceVis = 1.0;
    bool receiveSelfShadow = (sIn.MaterialFlags & MDA_MAT_RECEIVE_SELF_SHADOW) != 0u;
    float2 screenPixel = sIn.ScreenUv * g_ViewportMetrics.xy;

    if (isEye)
    {
        hairOnFaceVis = 1.0;
        return receiveSelfShadow
            ? MdaV2SampleFaceStageShadow(drawData, sIn.WorldPosition, lightDir, screenPixel, true)
            : 1.0;
    }

    if (isFace)
    {
        // Anime face surfaces omit 3D PCSM self-shadowing to eliminate nose/eyelid polygon artifacts;
        // bangs shadows come from smooth screen-space hair depth, while stage/building occlusion comes
        // cleanly from head-centered SceneCSM (MdaV2SampleFaceStageShadow).
        hairOnFaceVis = MdaV2SampleHairOnFaceShadow(sIn.WorldPosition, sIn.ScreenUv, drawData.FaceCenterWorld.w);
        return receiveSelfShadow
            ? MdaV2SampleFaceStageShadow(drawData, sIn.WorldPosition, lightDir, screenPixel, false)
            : 1.0;
    }

    if (!receiveSelfShadow)
        return 1.0;

    if (!isStage)
        return MdaV2SampleCharacterShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy);

    return MdaV2SampleStageShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy);
}

float3 StarRailV2ApplyTreatmentAlbedo(float3 albedoLinear, float valueContrast)
{
    if (abs(valueContrast) <= 1e-4)
        return max(albedoLinear, 0.0);
    float3 safeLin = max(albedoLinear, 0.0);
    float peakLin = max(safeLin.r, max(safeLin.g, safeLin.b));
    if (peakLin <= 1e-6)
        return float3(0.0, 0.0, 0.0);
    float hdrScale = max(peakLin, 1.0);
    float3 srgb = LinearToSrgbExact(safeLin / hdrScale);
    float val = max(srgb.r, max(srgb.g, srgb.b));
    if (val > 1e-5 && val <= 1.0)
        srgb = saturate(srgb * ((1.0 - valueContrast) + valueContrast * val));
    return max(SrgbToLinearExact(srgb) * hdrScale, 0.0);
}

float3 StarRailV2ShadowChromaBoost(float3 albedoLinear, float shadowHue)
{
    float hueAmt = saturate(shadowHue);
    if (hueAmt <= 1e-4)
        return float3(1.0, 1.0, 1.0);
    float peak = max(albedoLinear.r, max(albedoLinear.g, albedoLinear.b));
    if (peak <= 1e-4)
        return float3(1.0, 1.0, 1.0);
    float3 chromaLin = saturate(albedoLinear / peak);
    return pow(max(chromaLin, 1e-3), hueAmt * 0.45);
}

// Pure 2D analytical anime face cel lighting (zero 3D sphere gradient):
// keeps front and 3/4-front cheeks, nose, and mouth 100% clean flat-painted porcelain while cutting
// a crisp 1.5px fwidth cel shadow strictly along the averted outer cheek under strong side light.
float StarRailV2EvaluateFaceDimensionalLit(DrawConstantsData drawData, float3 worldPos, float3 lightDir)
{
    return MdaV2EvaluateAnimeFaceCel(drawData, worldPos, lightDir, 1.15);
}

// Two-Zone Anime Cel Compositor (aligned with Modern V2 BasePass.hlsl):
// Eliminates anti-shadow additive ambient washout so deep cool StarRail shadows stay crisp and vibrant.
float3 StarRailV2ComposeTwoZoneCel(float3 lightColor, float3 celShadowColor, float3 ambientBase, float litFactor)
{
    float lit = saturate(litFactor);
    float3 litEnergy = max(lightColor * 1.05, ambientBase);
    float3 shadowEnergy = celShadowColor * max(lightColor * 0.92, ambientBase);
    return lerp(shadowEnergy, litEnergy, lit);
}

float3 StarRailV2AuthoredSpecular(float3 n, float3 h, float3 specColorLinear, float specPower, float litFactor)
{
    float authoredLobe = pow(max(0.0, dot(n, h)), max(specPower, 1.0));
    // Smooth satin sheen + anti-aliased cel highlight core avoids binary cutout stickers on curved cloth/armor.
    float satin = smoothstep(0.16, 0.56, authoredLobe) * 0.22;
    float core = smoothstep(0.40, 0.78, authoredLobe) * 0.68;
    return max(specColorLinear, 0.0) * ((satin + core) * saturate(litFactor));
}

float3 StarRailV2ApplyLinearGrade(float3 colorLinear, float saturation, float contrast, float brightness, bool isFace)
{
    float3 safeLin = max(colorLinear, 0.0);
    float peakLin = max(safeLin.r, max(safeLin.g, safeLin.b));
    if (peakLin <= 1e-6)
        return float3(0.0, 0.0, 0.0);

    // Preserve linear HDR highlights (> 1.0) untouched while applying perceptual pigment grading
    // (peak-preserving chroma saturation + smoothstep S-curve contrast + Schlick brightness bias fixed at f(1)=1)
    // so midtones stay punchy without pushing lit diffuse whites/pastels over 1.0 linear.
    float hdrScale = max(peakLin, 1.0);
    float3 ldrLin = safeLin / hdrScale;
    float3 srgb = LinearToSrgbExact(ldrLin);
    float value = max(srgb.r, max(srgb.g, srgb.b));
    if (value <= 1e-5)
        return float3(0.0, 0.0, 0.0);

    float3 pigment = srgb / value;
    float chroma = 1.0 - min(pigment.r, min(pigment.g, pigment.b));
    float effSat = isFace ? lerp(max(saturation, 0.0), 1.0, 0.65) : max(saturation, 0.0);
    if (chroma > 1e-5 && abs(effSat - 1.0) > 1e-4)
        pigment = 1.0 + (pigment - 1.0) * min(effSat, 1.0 / chroma);

    float gradedValue = value;
    if (abs(contrast) > 1e-4)
    {
        float sCurve = gradedValue * gradedValue * (3.0 - 2.0 * gradedValue);
        gradedValue = saturate(gradedValue + (sCurve - gradedValue) * contrast * (0.35 + 0.65 * gradedValue));
    }
    float gain = max(brightness, 0.05);
    if (abs(gain - 1.0) > 1e-4)
        gradedValue = saturate((gradedValue * gain) / max(1.0 + (gain - 1.0) * gradedValue, 1e-5));

    return max(SrgbToLinearExact(saturate(pigment * gradedValue)) * hdrScale, 0.0);
}

#endif
