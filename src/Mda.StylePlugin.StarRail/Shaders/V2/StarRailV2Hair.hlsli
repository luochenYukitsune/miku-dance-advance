// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "StarRailV2Common.hlsli"

// Honkai: Star Rail V2 Dedicated Hair Surface (PCSM + Highlight/Shadow Maps + Anisotropic Rim + Chromatic Ambient)
// Plugin constants (32 bytes):
//   [0]  StarMcHairParameters: highlightCoeff, highlightBrightness, shadowCoeff, shadowSoftness
//   [16] StarMcHairSelection: intensity, useAlphaChannel, 0, 0
// Plugin Texture slot 0: StarMcHighlightMap (Linear)
// Plugin Texture slot 1: StarMcShadowMap (Linear)

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);
    float2 uvDx = ddx(sIn.Uv);
    float2 uvDy = ddy(sIn.Uv);

    float4 hairParams = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 hairSel = MdaV2LoadPluginFloat4(drawData, 16u);

    float3 geoN = StarRailV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && drawData.ReactiveAndPolicy.w > 0.5 && dot(geoN, sIn.ViewDir) < 0.0)
        geoN = -geoN;

    float4 albedoSample = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float sphereAlpha = 1.0;
    float3 albedo = albedoSample.rgb;
    if ((sIn.MaterialFlags & MDA_MAT_SPHERE_MULTIPLY) != 0u)
        albedo = MdaV2ApplySphereMap(drawData, albedo, geoN, sphereAlpha);
    float subTexAlpha = 1.0;
    if ((sIn.MaterialFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
        albedo = MdaV2ApplySubTexture(drawData, albedo, sIn.AdditionalUv, subTexAlpha);
    float alpha = saturate(albedoSample.a * sphereAlpha * subTexAlpha);

    float3 lightDir = StarRailV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float3 lightColor = MdaV2ResolveCharacterPrimaryLight(
        max(g_PrimaryLightColorAndFloor.rgb, 0.0) * max(g_PrimaryLightDirAndStrength.w, 0.0), false);

    float hairVisDummy = 1.0;
    float shadowVis = StarRailV2EvalPrimaryShadow(sIn, drawData, geoN, geoN, lightDir, false, false, false, worldDx, worldDy, hairVisDummy);
    MdaV2ClipGeometricCoverage(drawData, alpha, sIn.WorldNormal);
    alpha = MdaV2ApplySubTextureToonAlpha(drawData, alpha, sIn.MaterialFlags, dot(geoN, lightDir), shadowVis);
    float litFactor = StarRailV2LightResponse(dot(geoN, lightDir), shadowVis, 0.5, 0.06, 1.0, 1.0);

    MdaV2GiContext gi = MdaV2BeginRayGiAmbient(drawData, geoN, sIn.ScreenUv, true, false, sIn.MaterialFlags);
    float3 lowFreqAmbient = gi.LowFreqAmbient;
    float3 ambientBase = gi.AmbientBase;

    float3 toonShadow = MdaV2SampleToonRamp(drawData, 0.0);
    float3 shadowEnvTint = lerp(float3(1.0, 1.0, 1.0),
        max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
        g_AmbientTintAndStrength.w * 0.65);
    float3 litLight = max(lightColor * 1.05, ambientBase);
    float3 directColor = albedo * StarRailV2ComposeTwoZoneCel(lightColor, toonShadow * shadowEnvTint, ambientBase, litFactor);
    directColor = MdaV2ApplyCharacterRayGiAndAo(drawData, gi, albedo, directColor, litLight, toonShadow);
    bool hasPmxToon = (sIn.MaterialFlags & MDA_MAT_USE_PMX_TOON_RAMP) != 0u;
    float hueShift = g_LightingFeedback.z * (hasPmxToon ? 0.25 : 0.65);
    directColor = MdaV2ApplyTerminatorAndShadowHue(
        directColor, albedo, litFactor, g_LightingFeedback.y * 0.70 * smoothstep(0.18, 0.65, shadowVis), hueShift, false);
    float3 nativePaletteBudget = MdaV2ComputeNativePaletteBudget(
        drawData, sIn.MaterialFlags, albedo, litLight, directColor, toonShadow);

    // StarRail authored hair highlight mask evaluation using macro-blended crown normal & C1 smooth transitions
    float3 macroHairN = geoN;
    float3 radial = sIn.WorldPosition - drawData.FaceCenterWorld.xyz;
    float radialLenSq = dot(radial, radial);
    if (dot(drawData.FaceCenterWorld.xyz, drawData.FaceCenterWorld.xyz) > 1e-6 && radialLenSq > 0.0025 && radialLenSq < 1600.0)
    {
        float3 radialOut = radial * rsqrt(radialLenSq);
        macroHairN = StarRailV2SafeNormalize(lerp(geoN, radialOut, 0.45 * smoothstep(-0.20, 0.45, dot(geoN, radialOut))), geoN);
    }

    float4 packed = StarRailV2SamplePluginLevel(drawData, 0u, MDA_SAMPLER_LINEAR_WRAP, sIn.Uv, float4(0.0, 0.0, 0.0, 0.0));
    float r = StarRailV2SamplePluginLevel(drawData, 1u, MDA_SAMPLER_LINEAR_WRAP, sIn.Uv, float4(0.5, 0.5, 0.5, 1.0)).r;
    float highlightChannel = hairSel.y > 0.5 ? packed.a : packed.b;
    float k = saturate(highlightChannel + hairParams.x);
    float edge = 1.0 - saturate(r * hairParams.z);
    float x = dot(macroHairN, lightDir) * 0.5 + 0.5;
    float softness = max(hairParams.w, 0.02);
    float u = smoothstep(edge - softness, edge + softness * 0.35, x);
    float q = 0.05 + 0.95 * u;
    float f = smoothstep(0.58, 0.92, q);
    float gate = saturate(f * k);
    float addedBrightness = gate * (k + hairParams.y) * max(hairSel.x, 0.0);

    float litHairGate = smoothstep(0.20, 0.65, litFactor);
    float3 specBase = max(drawData.SpecularAndPower.rgb, albedo * 0.7 + 0.15);
    float3 authoredHairSpec = specBase * lightColor * (addedBrightness * litHairGate);
    float3 anisoSpec = MdaV2EvaluateHairAnisotropicSpecular(
        sIn.WorldPosition, geoN, lightDir, sIn.ViewDir, albedo, drawData.SpecularAndPower.rgb,
        g_LightingFeedback.w * 0.45, litFactor, 0.18, drawData.FaceCenterWorld.xyz,
        worldDx, worldDy, uvDx, uvDy) * lightColor;
    float3 totalHairSpec = MdaV2ApplyBoundedHairSpecular(directColor, authoredHairSpec + anisoSpec, shadowVis);

    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(
        drawData, sIn.WorldPosition, geoN, albedo, false, false, nativePaletteBudget);
    float3 finalHdr = SanitizeHdr(directColor + totalHairSpec + multiLight + max(drawData.EmissionAndCutoff.rgb, 0.0));

    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = geoN;
    sOut.Roughness = 0.55;
    sOut.ReactiveMask = saturate(max(drawData.ReactiveAndPolicy.x, 0.35));
    sOut.AoWeight = drawData.ReactiveAndPolicy.y;
    return sOut;
}
