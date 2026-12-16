// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "StarRailV2Common.hlsli"

// Honkai: Star Rail V2 Body Surface (MatCap + Dual Warm Terminator + Fresnel Rim, ZERO MikkTangentCorners!)
// Plugin constants (80 bytes):
//   [0]  BodyDetailMetalHighlight: detailStrength, metallicSaturation, highlightCoefficient, highlightStrength
//   [16] BodyShadowWarm: shadowCoefficient, shadowSoftness, shadowColorStrength, warmBandStrength
//   [32] BodyShadowColor: shadowColorLinear.rgb, swizzleMatcapBgr
//   [48] BodyRimColorStrength: rimColorLinear.rgb, rimStrength
//   [64] BodyRimShape: rimSize, rimDirectionRadians, rotationRadians, normalStrength
// Plugin Textures:
//   slot 0: MatcapNormalMap (Linear)
//   slot 1: BodyDetailMap (Linear)
//   slot 2: MatcapPMap (Linear)
//   slot 3: MatcapColorMap (Srgb or Linear)

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);
    float2 uvDx = ddx(sIn.Uv);
    float2 uvDy = ddy(sIn.Uv);

    float4 bodyDetailMetal = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 bodyShadowWarm = MdaV2LoadPluginFloat4(drawData, 16u);
    float4 bodyShadowColor = MdaV2LoadPluginFloat4(drawData, 32u);
    float4 bodyRimColor = MdaV2LoadPluginFloat4(drawData, 48u);
    float4 bodyRimShape = MdaV2LoadPluginFloat4(drawData, 64u);

    float4 albedoSample = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float subTexAlpha = 1.0;
    float3 albedo = albedoSample.rgb;
    if ((sIn.MaterialFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
        albedo = MdaV2ApplySubTexture(drawData, albedo, sIn.AdditionalUv, subTexAlpha);
    float alpha = saturate(albedoSample.a * subTexAlpha);

    float3 geoN = StarRailV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && drawData.ReactiveAndPolicy.w > 0.5 && dot(geoN, sIn.ViewDir) < 0.0)
        geoN = -geoN;

    // Clean cotangent normal perturbation (eliminates MikkTangentCorners PS barycentric interpolation)
    float2 normalRg = StarRailV2SamplePluginLevel(drawData, 0u, MDA_SAMPLER_LINEAR_WRAP, sIn.Uv, float4(0.5, 0.5, 1.0, 1.0)).rg;
    float3 shadingN = StarRailV2PerturbNormal(geoN, normalRg, bodyRimShape.w, worldDx, worldDy, uvDx, uvDy);

    float3 lightDir = StarRailV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float3 lightColor = MdaV2ResolveCharacterPrimaryLight(
        max(g_PrimaryLightColorAndFloor.rgb, 0.0) * max(g_PrimaryLightDirAndStrength.w, 0.0), false);

    float hairVisDummy = 1.0;
    float shadowVis = StarRailV2EvalPrimaryShadow(sIn, drawData, geoN, shadingN, lightDir, false, false, false, worldDx, worldDy, hairVisDummy);
    MdaV2ClipGeometricCoverage(drawData, alpha, sIn.WorldNormal);
    alpha = MdaV2ApplySubTextureToonAlpha(drawData, alpha, sIn.MaterialFlags, dot(geoN, lightDir), shadowVis);

    float4 pMap = StarRailV2SamplePluginLevel(drawData, 2u, MDA_SAMPLER_LINEAR_WRAP, sIn.Uv, float4(0.5, 0.5, 0.0, 1.0));
    float edge = 1.0 - bodyShadowWarm.x * pMap.r;
    float softness = max(bodyShadowWarm.y, 1e-4);
    float q = 0.05 + 0.95 * saturate((0.5 + 0.5 * dot(shadingN, lightDir) - (edge - softness)) / softness);
    float litFactor = saturate(q * 3.333333969116211 - 2.000000476837158) * shadowVis;

    // StarRail Body Palette Factor (self-multiplied shadow richness + dual warm bands)
    float3 c = max(albedo, 0.0);
    float val = saturate(max(c.x, max(c.y, c.z)));
    float3 squared = lerp(c, c * c, saturate(val + 0.5));
    float donorVal = max(squared.x, max(squared.y, squared.z));
    float3 recomposed = lerp(squared, donorVal.xxx, val * (1.0 - val) + 0.5);
    float3 ratio = float3(c.x > 1e-4 ? recomposed.x / c.x : 1.0, c.y > 1e-4 ? recomposed.y / c.y : 1.0, c.z > 1e-4 ? recomposed.z / c.z : 1.0);
    float3 shadowCol = max(bodyShadowColor.rgb, 0.0) * lerp(1.0, saturate(ratio), 0.35);
    float3 factor = lerp(shadowCol, float3(1.0, 1.0, 1.0), litFactor);
    float t = saturate(litFactor);
    float3 bandA = t < 0.5 ? lerp(1.0, float3(1.0, 0.80, 0.53), t * 2.0) : lerp(float3(1.0, 0.80, 0.53), 1.0, (t - 0.5) * 2.0);
    float3 bandB = t < 0.803021
        ? float3(0.45, 0.45, 0.45)
        : (t < 0.9 ? lerp(0.45, float3(1.0, 0.70, 0.43), (t - 0.803021) / (0.9 - 0.803021)) : lerp(float3(1.0, 0.70, 0.43), 1.0, (t - 0.9) / 0.1));
    factor *= lerp(1.0, bandA * bandB, saturate(bodyShadowWarm.w));
    float3 paletteFactor = lerp(float3(1.0, 1.0, 1.0), max(factor, 0.0), saturate(bodyShadowWarm.z));

    // Low-frequency chromatic scene ambient + RayGI
    MdaV2GiContext gi = MdaV2BeginRayGiAmbient(drawData, shadingN, sIn.ScreenUv, true, false, sIn.MaterialFlags);
    float3 lowFreqAmbient = gi.LowFreqAmbient;
    float3 ambientBase = gi.AmbientBase;
    float3 shadowEnvTint = lerp(float3(1.0, 1.0, 1.0),
        max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
        g_AmbientTintAndStrength.w * 0.55);
    float3 litEnergy = max(lightColor * 1.05, ambientBase);
    float3 shadowEnergy = shadowEnvTint * max(lightColor * 0.92, ambientBase);
    float3 directColor = albedo * paletteFactor * lerp(shadowEnergy, litEnergy, saturate(litFactor));
    directColor = MdaV2ApplyCharacterRayGiAndAo(drawData, gi, albedo, directColor, litEnergy, paletteFactor);
    float3 nativePaletteBudget = MdaV2ComputeNativePaletteBudget(
        drawData, sIn.MaterialFlags, albedo, litEnergy, directColor, paletteFactor);

    float3 halfVec = StarRailV2SafeNormalize(lightDir + sIn.ViewDir, shadingN);
    float directPeak = max(directColor.r, max(directColor.g, directColor.b));
    float specHeadroom = lerp(0.22, 1.0, saturate(1.06 - directPeak));
    float3 specContrib = StarRailV2AuthoredSpecular(shadingN, halfVec, drawData.SpecularAndPower.rgb, drawData.SpecularAndPower.w, litFactor) * lightColor * specHeadroom;

    // Stylized MatCap Metallic Accent (authored texture, cel-gated — NO realistic environment reflection!)
    float3 camRight, camUp, camForward, camBackward;
    bool isOrtho;
    StarRailV2CameraBasis(camRight, camUp, camForward, camBackward, isOrtho);

    float3 matcapDelta = float3(0.0, 0.0, 0.0);
    if (bodyDetailMetal.w > 1e-4)
    {
        float3 nc = float3(dot(shadingN, camRight), dot(shadingN, camUp), -dot(shadingN, camForward));
        float sn, cs;
        sincos(bodyRimShape.z, sn, cs);
        float2 capUv = float2(0.5 + 0.5 * (cs * nc.x + sn * nc.z), 0.5 - 0.5 * nc.y);
        float3 cap = StarRailV2SamplePluginLevel(drawData, 3u, MDA_SAMPLER_LINEAR_WRAP, capUv, float4(0.5, 0.5, 0.5, 1.0)).rgb;
        if (bodyShadowColor.w > 0.5) cap = cap.bgr;
        float maxC = max(c.x, max(c.y, c.z));
        float chroma = maxC - min(c.x, min(c.y, c.z));
        float satScale = chroma > 1e-5 ? min(bodyDetailMetal.y, maxC / chroma) : 1.0;
        float3 metal = maxC + (c - maxC) * satScale;
        float3 changed = lerp(metal, metal * 2.0, cap);
        float k = saturate(bodyDetailMetal.z + pMap.b);
        float gate = saturate(litFactor * k) * saturate(bodyDetailMetal.w);
        matcapDelta = (changed - c) * gate * max(lightColor, ambientBase);
    }

    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(
        drawData, sIn.WorldPosition, shadingN, albedo, false, false, nativePaletteBudget);
    float3 color = max(directColor + specContrib + matcapDelta + multiLight + max(drawData.EmissionAndCutoff.rgb, 0.0), 0.0);

    // StarRail Directional Fresnel Rim
    if (bodyRimColor.w > 1e-4)
    {
        float3 eye = isOrtho ? camBackward : sIn.ViewDir;
        float cosine = saturate(abs(dot(geoN, eye)));
        float transmitted = sqrt(max(1.0 - (1.0 - cosine * cosine) * 0.25, 0.0));
        float rs = (cosine - 2.0 * transmitted) / max(cosine + 2.0 * transmitted, 1e-5);
        float rp = (2.0 * cosine - transmitted) / max(2.0 * cosine + transmitted, 1e-5);
        float fresnel = 0.5 * (rs * rs + rp * rp);
        float2 nc = float2(dot(geoN, camRight), dot(geoN, camUp));
        float sn, cs;
        sincos(bodyRimShape.y, sn, cs);
        nc = float2(cs * nc.x - sn * nc.y, sn * nc.x + cs * nc.y) * 0.5 - 0.5;
        float gradient = max(1.0 - dot(nc, nc), 0.0);
        float directional = saturate(gradient / 0.2);
        float rMask = smoothstep(0.1, 0.2, (directional + bodyRimShape.x - 1.0) * fresnel) * saturate(bodyRimColor.w);
        color = lerp(color, max(bodyRimColor.rgb, 0.0) * max(lightColor, ambientBase), saturate(rMask));
    }

    float terminatorReact = saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.45;
    sOut.ColorLinear = SanitizeHdr(color);
    sOut.Alpha = alpha;
    sOut.ShadingNormal = shadingN;
    sOut.Roughness = lerp(0.75, 0.28, saturate(pMap.b * bodyDetailMetal.w));
    sOut.ReactiveMask = saturate(max(drawData.ReactiveAndPolicy.x, terminatorReact));
    sOut.AoWeight = drawData.ReactiveAndPolicy.y;
    return sOut;
}
