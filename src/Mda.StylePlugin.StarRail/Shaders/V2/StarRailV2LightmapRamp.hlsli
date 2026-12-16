// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "StarRailV2Common.hlsli"

// Honkai: Star Rail V2 Partitioned LightMap Cool/Warm Ramp Surface
// Plugin constants (48 bytes):
//   [0]  StarRampParams0: stripCount, rampMix, shadowSoftness, shadowStrength
//   [16] StarRampParams1: specularStrength, specularPower, hasCoolRamp, rampIsSrgb
//   [32] StarRampChannels: shadowIsRed, specularIsAlpha, 0, 0
// Plugin Textures:
//   slot 0: StarRampLightmap (Linear)
//   slot 1: StarWarmRampMap (Linear raw texels, optionally sRGB-decoded in shader)
//   slot 2: StarCoolRampMap (optional)

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);

    float4 rp0 = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 rp1 = MdaV2LoadPluginFloat4(drawData, 16u);
    float4 rch = MdaV2LoadPluginFloat4(drawData, 32u);

    float4 albedoSample = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float subTexAlpha = 1.0;
    float3 albedo = albedoSample.rgb;
    if ((sIn.MaterialFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
        albedo = MdaV2ApplySubTexture(drawData, albedo, sIn.AdditionalUv, subTexAlpha);
    float alpha = saturate(albedoSample.a * subTexAlpha);

    float3 geoN = StarRailV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && drawData.ReactiveAndPolicy.w > 0.5 && dot(geoN, sIn.ViewDir) < 0.0)
        geoN = -geoN;

    float3 lightDir = StarRailV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float3 lightColor = MdaV2ResolveCharacterPrimaryLight(
        max(g_PrimaryLightColorAndFloor.rgb, 0.0) * max(g_PrimaryLightDirAndStrength.w, 0.0), false);

    float4 lm = StarRailV2SamplePluginLevel(drawData, 0u, MDA_SAMPLER_LINEAR_WRAP, sIn.Uv, float4(0.5, 0.5, 0.0, 0.0));
    float shadowMask = rch.x > 0.5 ? lm.r : lm.g;
    float specMask = rch.y > 0.5 ? lm.a : lm.b;

    float hairVisDummy = 1.0;
    float shadowVis = StarRailV2EvalPrimaryShadow(sIn, drawData, geoN, geoN, lightDir, false, false, false, worldDx, worldDy, hairVisDummy);
    MdaV2ClipGeometricCoverage(drawData, alpha, sIn.WorldNormal);
    alpha = MdaV2ApplySubTextureToonAlpha(drawData, alpha, sIn.MaterialFlags, dot(geoN, lightDir), shadowVis);

    float halfLambert = saturate(dot(geoN, lightDir) * 0.5 + 0.5);
    float scaled = halfLambert * 2.0 * shadowMask;
    float halfWidth = max(rp0.z * 0.2, 0.0);
    float band = halfWidth <= 1e-5
        ? (scaled >= 0.4 ? 1.0 : 0.0)
        : saturate((scaled - (0.4 - halfWidth)) / (2.0 * halfWidth));
    float litFactor = band * shadowVis;

    // Partitioned multi-strip Warm/Cool Ramp LUT sampling
    float rampU = saturate(0.5 * litFactor + (max(shadowMask, 0.001) * 0.85 + 0.15));
    float strips = max(rp0.x, 1.0);
    float row = fmod(floor(saturate(lm.a) * strips), strips);
    float rampV = 1.0 - (row + 0.5) / strips;
    bool decodeSrgb = rp1.w > 0.5;

    float3 warmRamp = StarRailV2SampleClosestClamp(drawData, 1u, float2(rampU, rampV), decodeSrgb, float3(1.0, 1.0, 1.0));
    float3 rampColor = warmRamp;
    if (rp1.z > 0.5)
    {
        float3 coolRamp = StarRailV2SampleClosestClamp(drawData, 2u, float2(rampU, rampV), decodeSrgb, warmRamp);
        rampColor = lerp(coolRamp, warmRamp, saturate(rp0.y));
    }
    float gamma = max(rp0.w, 0.0);
    float3 paletteFactor = gamma <= 1e-5 ? float3(1.0, 1.0, 1.0) : pow(max(rampColor, 0.0), gamma);

    MdaV2GiContext gi = MdaV2BeginRayGiAmbient(drawData, geoN, sIn.ScreenUv, true, false, sIn.MaterialFlags);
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

    // LightMap-masked stylized specular
    float3 specContrib = float3(0.0, 0.0, 0.0);
    if (rp1.x > 0.0)
    {
        float3 alignedView = dot(geoN, sIn.ViewDir) < 0.0 ? -sIn.ViewDir : sIn.ViewDir;
        float3 halfVec = StarRailV2SafeNormalize(lightDir + alignedView, geoN);
        float lobe = pow(max(dot(geoN, halfVec), 0.001), max(rp1.y, 1.0));
        float3 rawSpec = lightColor * (saturate(lobe * specMask) * litFactor * rp1.x);
        specContrib = max(rawSpec, 0.0) * shadowVis;
    }

    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(
        drawData, sIn.WorldPosition, geoN, albedo, false, false, nativePaletteBudget);
    float3 finalHdr = SanitizeHdr(directColor + specContrib + multiLight + max(drawData.EmissionAndCutoff.rgb, 0.0));

    float terminatorReact = saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.45;
    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = geoN;
    sOut.Roughness = lerp(0.75, 0.30, saturate(specMask));
    sOut.ReactiveMask = saturate(max(drawData.ReactiveAndPolicy.x, terminatorReact));
    sOut.AoWeight = drawData.ReactiveAndPolicy.y;
    return sOut;
}
