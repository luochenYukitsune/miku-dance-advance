// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "WutheringV2Common.hlsli"

// Wuthering Waves V2 FaceSDF Surface (cleanly composed with Screen-Space Hair-on-Face Shadow — ZERO 90% suppression!)
// Plugin constants (48 bytes):
//   [0]  FaceSdfForward.xyz
//   [16] FaceSdfRight.xyz
//   [32] FaceSdfParameters: transition, offset, useAlpha, faceNormalWeight
// Plugin Texture slot 0: FaceSdfMap (Linear)

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);

    float4 fwdVec = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 rightVec = MdaV2LoadPluginFloat4(drawData, 16u);
    float4 sdfParams = MdaV2LoadPluginFloat4(drawData, 32u);

    float width = max(sdfParams.x, 0.001);
    float offset = sdfParams.y;
    bool useAlpha = sdfParams.z > 0.5;
    float faceNormalWeight = sdfParams.w > 0.0 ? sdfParams.w : 1.0;

    float3 lightDir = WutheringV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float animeFaceCelLit = WutheringV2EvaluateFaceDimensionalLit(drawData, sIn.WorldPosition, lightDir);

    float3 geoN = WutheringV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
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

    float3 lightColor = MdaV2ResolveCharacterPrimaryLight(
        max(g_PrimaryLightColorAndFloor.rgb, 0.0) * max(g_PrimaryLightDirAndStrength.w, 0.0), true);

    float f = dot(fwdVec.xyz, lightDir);
    float r = dot(rightVec.xyz, lightDir);
    float planeLenSq = f * f + r * r;
    bool isVerticalFallback = (planeLenSq <= 1e-8);
    float3 shadingN = geoN;
    if (isVerticalFallback)
    {
        float sphereWeight = drawData.FaceBasisForward.w > 1e-4 ? drawData.FaceBasisForward.w : 0.94;
        shadingN = MdaV2BlendFaceSphereNormal(sIn.WorldPosition, geoN, drawData.FaceCenterWorld.xyz, sphereWeight);
    }

    float sdfBand = 1.0;
    if (!isVerticalFallback)
    {
        float invLen = rsqrt(planeLenSq);
        f *= invLen;
        r *= invLen;
        float2 faceUv = sIn.Uv;
        if (r > 0.0) faceUv.x = 1.0 - faceUv.x;
        float4 sdfSample = WutheringV2SamplePluginLevel(drawData, 0u, MDA_SAMPLER_LINEAR_WRAP, faceUv, float4(1.0, 1.0, 1.0, 1.0));
        float sdf = useAlpha ? sdfSample.a : sdfSample.r;
        float center = offset - (f * 0.5 + 0.5);
        float q0 = saturate((sdf - center + width) / max(2.0 * width, 1e-5));
        sdfBand = saturate((q0 - 0.35) / 0.15);
        sdfBand = lerp(1.0, sdfBand, saturate(faceNormalWeight));
    }

    // Compose FaceSDF cleanly with head-centered stage CSM shadow and Screen-Space Hair-on-Face Shadow (never suppressed!)
    float hairOnFaceVis = MdaV2SampleHairOnFaceShadow(sIn.WorldPosition, sIn.ScreenUv, drawData.FaceCenterWorld.w);
    bool receiveSelfShadow = (sIn.MaterialFlags & MDA_MAT_RECEIVE_SELF_SHADOW) != 0u;
    float2 screenPixel = sIn.ScreenUv * g_ViewportMetrics.xy;
    float stageShadowVis = receiveSelfShadow
        ? MdaV2SampleFaceStageShadow(drawData, sIn.WorldPosition, lightDir, screenPixel, false)
        : 1.0;
    MdaV2ClipGeometricCoverage(drawData, alpha, sIn.WorldNormal);
    alpha = MdaV2ApplySubTextureToonAlpha(drawData, alpha, sIn.MaterialFlags, dot(geoN, lightDir), stageShadowVis);

    float litFactor;
    float effectiveHairVis;
    if (isVerticalFallback)
    {
        float celLit = animeFaceCelLit * stageShadowVis;
        if (drawData.StylizedLightParams.z > 0.5 && drawData.StylizedFaceLightDir.w > 0.5)
        {
            float3 flDir = WutheringV2SafeNormalize(drawData.StylizedFaceLightDir.xyz, -g_CameraForwardAndNear.xyz);
            float headDirLit = saturate(dot(flDir, lightDir));
            litFactor = lerp(celLit, max(celLit, headDirLit * stageShadowVis), saturate(drawData.StylizedLightParams.y) * 0.55);
        }
        else
        {
            litFactor = celLit;
        }
        effectiveHairVis = lerp(1.0, hairOnFaceVis, smoothstep(0.18, 0.50, litFactor));
    }
    else
    {
        float faceLitBeforeHair = sdfBand * stageShadowVis;
        effectiveHairVis = lerp(1.0, hairOnFaceVis, smoothstep(0.18, 0.50, faceLitBeforeHair));
        litFactor = min(faceLitBeforeHair, effectiveHairVis);
    }

    MdaV2GiContext gi = MdaV2BeginRayGiAmbient(drawData, shadingN, sIn.ScreenUv, true, false, sIn.MaterialFlags);
    float3 lowFreqAmbient = gi.LowFreqAmbient;
    float3 ambientBase = gi.AmbientBase;

    float3 toonShadow = MdaV2SampleToonRamp(drawData, 0.0);
    float3 shadowEnvTint = lerp(float3(1.0, 1.0, 1.0),
        max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
        g_AmbientTintAndStrength.w * 0.22);
    float3 celShadow = toonShadow * shadowEnvTint;

    float3 litLight = max(lightColor * 1.05, ambientBase);
    float3 directColor = albedo * WutheringV2ComposeTwoZoneCel(lightColor, celShadow, ambientBase, litFactor);
    directColor = MdaV2ApplyCharacterRayGiAndAo(drawData, gi, albedo, directColor, litLight, toonShadow);
    if (effectiveHairVis < 0.999)
    {
        directColor = MdaV2ApplyWarmHairShadowTint(directColor, albedo, max(lightColor * 0.95, ambientBase), effectiveHairVis);
    }

    float3 specContrib = float3(0.0, 0.0, 0.0);
    if (isVerticalFallback)
    {
        float faceTermStrength = g_LightingFeedback.y * 0.24 * smoothstep(0.22, 0.65, stageShadowVis);
        directColor = MdaV2ApplyTerminatorAndShadowHue(directColor, albedo, litFactor, faceTermStrength, 0.0, true);
    }
    else
    {
        directColor = MdaV2ApplyTerminatorAndShadowHue(
            directColor, albedo, litFactor, g_LightingFeedback.y * 0.45 * smoothstep(0.22, 0.65, stageShadowVis), 0.0, true);

        float3 halfVec = WutheringV2SafeNormalize(lightDir + sIn.ViewDir, geoN);
        float directPeak = max(directColor.r, max(directColor.g, directColor.b));
        float specHeadroom = lerp(0.18, 1.0, saturate(1.04 - directPeak));
        specContrib = WutheringV2BoundedSpecular(geoN, halfVec, drawData.SpecularAndPower.rgb, drawData.SpecularAndPower.w, litFactor) * lightColor * (0.35 * specHeadroom);
    }

    float3 nativePaletteBudget = MdaV2ComputeNativePaletteBudget(
        drawData, sIn.MaterialFlags, albedo, litLight, directColor, toonShadow);
    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(
        drawData, sIn.WorldPosition, shadingN, albedo, true, false, nativePaletteBudget);
    float3 finalHdr = directColor + specContrib + multiLight;
    if (drawData.PluginBufferMeta.y >= 64u)
    {
        float4 gradeParams = MdaV2LoadPluginFloat4(drawData, 48u);
        finalHdr = WutheringV2ApplyLinearGrade(finalHdr, gradeParams.x, gradeParams.y, gradeParams.z, true);
    }
    else if (isVerticalFallback)
    {
        finalHdr = WutheringV2ApplyLinearGrade(finalHdr, 1.0, 0.0, 1.0, true);
    }
    finalHdr = SanitizeHdr(finalHdr + max(drawData.EmissionAndCutoff.rgb, 0.0));

    float terminatorReact = saturate(1.0 - abs(litFactor - 0.5) * 6.0) * (isVerticalFallback ? 0.42 : 0.45);
    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = shadingN;
    sOut.Roughness = isVerticalFallback ? 0.74 : 0.82;
    sOut.ReactiveMask = saturate(max(drawData.ReactiveAndPolicy.x, terminatorReact));
    sOut.AoWeight = isVerticalFallback ? drawData.ReactiveAndPolicy.y : 0.0;
    return sOut;
}
