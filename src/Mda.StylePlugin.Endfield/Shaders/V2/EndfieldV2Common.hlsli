// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#ifndef MDA_ENDFIELD_V2_COMMON_HLSLI
#define MDA_ENDFIELD_V2_COMMON_HLSLI

#include "ModernV2/Common.hlsli"
#include "ModernV2/SurfaceContract.hlsli"
#include "ModernV2/MaterialCommon.hlsli"
#include "ModernV2/ShadowSampling.hlsli"
#include "ModernV2/LightingFeedback.hlsli"

float3 EndfieldV2SafeNormalize(float3 value, float3 fallback)
{
    float lenSq = dot(value, value);
    return (lenSq > 1e-12 && all(isfinite(value))) ? value * rsqrt(lenSq) : fallback;
}

uint EndfieldV2GetPluginTexIdx(DrawConstantsData drawData, uint slotIndex)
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

// Samples a dynamically routed plugin slot:
//   slotCode < 0  -> fallbackColor
//   slotCode 0..7 -> bindless PluginTexIndices slot 0..7
//   slotCode == 8 -> material's own diffuse texture (drawData.TexIndices0.x)
float4 EndfieldV2SampleRoutedTex(DrawConstantsData drawData, float slotCode, uint samplerIdx, float2 uv, float4 fallbackColor)
{
    int code = (int)round(slotCode);
    if (code < 0)
        return fallbackColor;
    uint texIdx = (code == 8) ? drawData.TexIndices0.x : EndfieldV2GetPluginTexIdx(drawData, (uint)code);
    if (texIdx == MDA_INVALID_RESOURCE)
        return fallbackColor;
    return SampleBindless2DLevel(texIdx, samplerIdx, uv, 0.0);
}

void EndfieldV2CameraBasis(out float3 camRight, out float3 camUp, out float3 camForward, out float3 camBackward, out bool isOrtho)
{
    camRight = EndfieldV2SafeNormalize(float3(g_View._11, g_View._21, g_View._31), float3(1.0, 0.0, 0.0));
    camUp = EndfieldV2SafeNormalize(float3(g_View._12, g_View._22, g_View._32), float3(0.0, 1.0, 0.0));
    camForward = EndfieldV2SafeNormalize(g_CameraForwardAndNear.xyz, float3(0.0, 0.0, 1.0));
    camBackward = -camForward;
    isOrtho = g_CameraEyeAndOrtho.w > 0.5;
}

// Clean screen-space cotangent normal mapping (precomputed-derivative overload: callers hoist ddx/ddy BEFORE clip/discard and branches).
float3 EndfieldV2PerturbNormal(float3 geoNormal, float2 normalRg, float strength, float3 dp1, float3 dp2, float2 duv1, float2 duv2, out float3 fullPerturbed)
{
    fullPerturbed = geoNormal;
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
    fullPerturbed = EndfieldV2SafeNormalize(tangent * xy.x + bitangent * xy.y + geoNormal * z, geoNormal);
    if (strength <= 1e-4)
        return geoNormal;
    return EndfieldV2SafeNormalize(geoNormal + (fullPerturbed - geoNormal) * max(strength, 0.0), geoNormal);
}

// Legacy overload computing derivatives directly (callers must invoke in non-divergent flow).
float3 EndfieldV2PerturbNormal(float3 worldPos, float3 geoNormal, float2 uv, float2 normalRg, float strength, out float3 fullPerturbed)
{
    float3 dp1 = ddx(worldPos);
    float3 dp2 = ddy(worldPos);
    float2 duv1 = ddx(uv);
    float2 duv2 = ddy(uv);
    return EndfieldV2PerturbNormal(geoNormal, normalRg, strength, dp1, dp2, duv1, duv2, fullPerturbed);
}

// Endfield signature three-knot diffuse response.
float EndfieldV2LightResponse(float ndotl, float visibility, float threshold, float transitionWidth, float normalWeight, float shadowWeight)
{
    float halfLambert = saturate(ndotl * 0.5 + 0.5);
    float band;
    if (transitionWidth <= 1e-5)
    {
        band = halfLambert >= threshold ? 1.0 : 0.0;
    }
    else
    {
        float lowerThreshold = threshold - transitionWidth;
        float upperThreshold = threshold + transitionWidth;
        float halfTransition = transitionWidth * 0.25;
        float lowerBand = smoothstep(lowerThreshold - halfTransition, lowerThreshold + halfTransition, halfLambert);
        float upperBand = smoothstep(upperThreshold - halfTransition, upperThreshold + halfTransition, halfLambert);
        band = 0.5 * lowerBand + 0.5 * upperBand;
    }
    band = lerp(1.0, band, saturate(normalWeight));
    float vis = lerp(1.0, visibility, saturate(shadowWeight));
    return band * vis;
}

float EndfieldV2EvalPrimaryShadow(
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

    float rawVis = !isStage
        ? MdaV2SampleCharacterShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy)
        : MdaV2SampleStageShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy);
    return (drawData.StylizedLightParams.z > 0.5)
        ? lerp(1.0, rawVis, saturate(drawData.StylizedLightParams.x))
        : rawVis;
}

// Analytical exact Endfield 3-row Shadow ColorBand LUT (matches EndfieldShadowLut.cs without extra buffer bindings).
float3 EndfieldV2ShadowLut(uint row, float q)
{
    float x = saturate(q);
    float3 left = (row == 2u) ? float3(1.0, 1.0, 1.0) : float3(0.5, 0.5, 0.5);
    float3 middle = (row == 0u)
        ? float3(0.80000001, 0.80000001, 0.80000001)
        : ((row == 1u) ? float3(1.0, 0.85318011, 0.68142456) : float3(1.0, 0.89999998, 0.75));
    if (x <= 0.5)
        return lerp(left, middle, x * 2.0);
    return lerp(middle, float3(1.0, 1.0, 1.0), (x - 0.5) * 2.0);
}

float3 EndfieldV2Overlay(float3 a, float3 b, float factor)
{
    float3 lower = a * ((1.0 - factor) + 2.0 * factor * b);
    float3 upper = 1.0 - ((1.0 - factor) + 2.0 * factor * (1.0 - b)) * (1.0 - a);
    return float3(a.x < 0.5 ? lower.x : upper.x, a.y < 0.5 ? lower.y : upper.y, a.z < 0.5 ? lower.z : upper.z);
}

float EndfieldV2ExactFresnel(float cosine, bool front)
{
    float eta = front ? 2.0 : 0.5;
    float transmittedSq = (1.0 - cosine * cosine) / (eta * eta);
    if (transmittedSq >= 1.0)
        return 1.0;
    float ct = sqrt(max(1.0 - transmittedSq, 0.0));
    float rs = (cosine - eta * ct) / max(cosine + eta * ct, 1e-5);
    float rp = (eta * cosine - ct) / max(eta * cosine + ct, 1e-5);
    return (rs * rs + rp * rp) * 0.5;
}

float3 EndfieldV2AdjustHsv(float3 rgb, float satScale, float valueScale)
{
    float3 c = max(rgb, 0.0);
    float hi = max(c.r, max(c.g, c.b));
    float lo = min(c.r, min(c.g, c.b));
    float chroma = hi - lo;
    float sat = hi <= 1e-5 ? 0.0 : saturate((chroma / hi) * satScale);
    float val = hi * valueScale;
    if (sat <= 1e-5)
        return val.xxx;

    float hue = 0.0;
    if (c.r == hi) hue = (c.g - c.b) / chroma;
    else if (c.g == hi) hue = 2.0 + (c.b - c.r) / chroma;
    else hue = 4.0 + (c.r - c.g) / chroma;
    hue = frac(hue / 6.0 + 1.0);

    float sector = hue * 6.0;
    float whole = floor(sector);
    float fraction = sector - whole;
    float low = val * (1.0 - sat);
    float falling = val * (1.0 - sat * fraction);
    float rising = val * (1.0 - sat * (1.0 - fraction));
    if (whole < 1.0) return float3(val, rising, low);
    if (whole < 2.0) return float3(falling, val, low);
    if (whole < 3.0) return float3(low, val, rising);
    if (whole < 4.0) return float3(low, falling, val);
    if (whole < 5.0) return float3(rising, low, val);
    return float3(val, low, falling);
}

float3 EndfieldV2ApplyTreatmentAlbedo(float3 albedoLinear, float valueContrast)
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

float3 EndfieldV2ShadowChromaBoost(float3 albedoLinear, float shadowHue)
{
    float hueAmt = saturate(shadowHue);
    if (hueAmt <= 1e-4)
        return float3(1.0, 1.0, 1.0);
    float peak = max(albedoLinear.r, max(albedoLinear.g, albedoLinear.b));
    if (peak <= 1e-4)
        return float3(1.0, 1.0, 1.0);
    float3 chromaLin = saturate(albedoLinear / peak);
    return pow(max(chromaLin, 1e-3), hueAmt * 0.55);
}

// Pure 2D cylindrical analytical anime face cel lighting (zero 3D sphere gradient):
// keeps front and 3/4-front cheeks, nose, and mouth spotless airy porcelain while cutting
// a crisp smooth 2D cel shadow strictly along the averted outer cheek under strong side light.
float EndfieldV2EvaluateFaceDimensionalLit(DrawConstantsData drawData, float3 worldPos, float3 lightDir)
{
    return MdaV2EvaluateAnimeFaceCel(drawData, worldPos, lightDir, 1.15);
}

// Two-Zone Anime Cel Compositor (aligned with Modern V2 BasePass.hlsl):
// Eliminates anti-shadow additive ambient washout so Endfield's signature bright airy shadow floor stays unmistakable.
float3 EndfieldV2ComposeTwoZoneCel(float3 lightColor, float3 celShadowColor, float3 ambientBase, float litFactor)
{
    float lit = saturate(litFactor);
    float3 litEnergy = max(lightColor * 1.05, ambientBase);
    float3 shadowEnergy = celShadowColor * max(lightColor * 0.92, ambientBase);
    return lerp(shadowEnergy, litEnergy, lit);
}

float3 EndfieldV2ApplyLinearGrade(float3 colorLinear, float saturation, float contrast, float brightness, bool isFace)
{
    float3 safeLin = max(colorLinear, 0.0);
    float peakLin = max(safeLin.r, max(safeLin.g, safeLin.b));
    if (peakLin <= 1e-6)
        return float3(0.0, 0.0, 0.0);

    // Preserve linear HDR highlights (> 1.0) untouched while applying perceptual pigment grading
    // (peak-preserving chroma saturation + smoothstep S-curve contrast + Schlick brightness bias fixed at f(1)=1)
    // so Endfield's airy bright midtones stay crisp without pushing lit diffuse whites/pastels over 1.0 linear.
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
        gradedValue = saturate(lerp(gradedValue, gradedValue * gradedValue * (3.0 - 2.0 * gradedValue), contrast));
    float gain = max(brightness, 0.05);
    float linearGain = 1.0;
    if (abs(gain - 1.0) > 1e-4)
    {
        gradedValue = saturate((gradedValue * gain) / max(1.0 + (gain - 1.0) * gradedValue, 1e-5));
        if (gain < 1.0)
            linearGain = pow(gain, 0.75);
        else if (gain > 1.30)
            linearGain = 1.0 + (gain - 1.30) * 0.85;
    }

    return max(SrgbToLinearExact(saturate(pigment * gradedValue)) * hdrScale * linearGain, 0.0);
}

#endif
