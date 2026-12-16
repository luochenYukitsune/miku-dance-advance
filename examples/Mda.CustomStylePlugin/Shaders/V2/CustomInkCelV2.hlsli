// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "ModernV2/Common.hlsli"
#include "ModernV2/SurfaceContract.hlsli"
#include "ModernV2/MaterialCommon.hlsli"
#include "ModernV2/ShadowSampling.hlsli"
#include "ModernV2/LightingFeedback.hlsli"

// Reference third-party Modern V2 style shader: two-band ink-cel shading with procedural
// 256x4 LUT (plugin texture slot 0), warm washi paper wash, grazing sumi-ink contour darkening,
// and optional Ink Rim Accent highlight.

float2 CustomInkClampLutUv(float u, int rowIndex)
{
    float clampedU = clamp(u, 0.5 / 256.0, 255.5 / 256.0);
    float centerV = ((float)rowIndex + 0.5) / 4.0;
    return float2(clampedU, centerV);
}

float3 CustomInkSafeNormalize(float3 value, float3 fallback)
{
    float lenSq = dot(value, value);
    return (lenSq > 1e-12 && all(isfinite(value))) ? value * rsqrt(lenSq) : fallback;
}

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    uint role = sIn.SemanticRole;
    uint semFlags = sIn.SemanticFlags;
    uint matFlags = sIn.MaterialFlags;

    bool isStage = (role == MDA_ROLE_STAGE) || ((semFlags & MDA_SEM_IS_CHARACTER) == 0u);
    bool isFace = (role == MDA_ROLE_FACE);
    bool isEye = (role == MDA_ROLE_EYE) || (role == MDA_ROLE_EYEBROW) || (role == MDA_ROLE_EYELASH);
    bool isHair = (role == MDA_ROLE_HAIR);

    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);
    float3 geoN = CustomInkSafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && drawData.ReactiveAndPolicy.w > 0.5 && dot(geoN, sIn.ViewDir) < 0.0)
        geoN = -geoN;

    float4 albedoSample = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float sphereAlpha = 1.0;
    float3 albedo = albedoSample.rgb;
    if ((matFlags & MDA_MAT_SPHERE_MULTIPLY) != 0u)
        albedo = MdaV2ApplySphereMap(drawData, albedo, geoN, sphereAlpha);
    float subTexAlpha = 1.0;
    if ((matFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
        albedo = MdaV2ApplySubTexture(drawData, albedo, sIn.AdditionalUv, subTexAlpha);

    float alpha = saturate(albedoSample.a * sphereAlpha * subTexAlpha);

    float4 edgeAndRim = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 paperTint = MdaV2LoadPluginFloat4(drawData, 16u);
    float inkEdgeStrength = drawData.PluginBufferMeta.y >= 16u ? saturate(edgeAndRim.x) : 0.38;
    float rimIntensity = drawData.PluginBufferMeta.y >= 16u ? max(edgeAndRim.y, 0.0) : 0.24;
    float accentBoost = drawData.PluginBufferMeta.y >= 16u ? max(edgeAndRim.z, 0.0) : 0.0;
    float3 inkPaperTint = (drawData.PluginBufferMeta.y >= 32u && dot(paperTint.rgb, paperTint.rgb) > 1e-4)
        ? paperTint.rgb
        : float3(0.91, 0.79, 0.64);

    float3 lightDir = CustomInkSafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float3 lightColor = max(g_PrimaryLightColorAndFloor.rgb, 0.0) * max(g_PrimaryLightDirAndStrength.w, 0.0);
    if (!isStage)
        lightColor = MdaV2ResolveCharacterPrimaryLight(lightColor, isFace || isEye);

    float3 shadingN = geoN;
    if (isFace && drawData.FaceBasisForward.w > 1e-4)
        shadingN = MdaV2BlendFaceSphereNormal(sIn.WorldPosition, geoN, drawData.FaceCenterWorld.xyz, drawData.FaceBasisForward.w);

    float shadowVis = 1.0;
    float hairOnFaceVis = 1.0;
    float faceStageVis = 1.0;
    bool receiveSelfShadow = (matFlags & MDA_MAT_RECEIVE_SELF_SHADOW) != 0u;
    float2 screenPixel = sIn.ScreenUv * g_ViewportMetrics.xy;

    if (isFace || isEye)
    {
        hairOnFaceVis = isFace ? MdaV2SampleHairOnFaceShadow(sIn.WorldPosition, sIn.ScreenUv, drawData.FaceCenterWorld.w) : 1.0;
        if (receiveSelfShadow)
            faceStageVis = MdaV2SampleFaceStageShadow(drawData, sIn.WorldPosition, lightDir, screenPixel, isEye);
        shadowVis = faceStageVis;
    }
    else if (receiveSelfShadow)
    {
        shadowVis = isStage
            ? MdaV2SampleStageShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy)
            : MdaV2SampleCharacterShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy);
    }

    float rawNdotL = dot(shadingN, lightDir);
    MdaV2ClipGeometricCoverage(drawData, alpha, sIn.WorldNormal);
    alpha = MdaV2ApplySubTextureToonAlpha(drawData, alpha, matFlags, dot(geoN, lightDir), shadowVis);
    float halfLambert = saturate(rawNdotL * 0.5 + 0.5);
    float rampCoord = saturate(0.5 + (halfLambert - 0.52) / 0.12);
    float4 lutRow0 = MdaV2SamplePluginTex2D(drawData, 0u, MDA_SAMPLER_LINEAR_CLAMP, CustomInkClampLutUv(rampCoord, 0), float4(smoothstep(0.44, 0.56, rampCoord), 1.0, 0.0, 1.0));
    float band = lerp(lutRow0.g * 0.18, 1.0, lutRow0.r) * shadowVis;
    if (isEye)
        band = lerp(0.85, 1.0, band);

    MdaV2GiContext gi = MdaV2BeginRayGiAmbient(drawData, shadingN, sIn.ScreenUv, !isStage, isStage, matFlags);
    float3 lowFreqAmbient = gi.LowFreqAmbient;
    float3 ambientBase = gi.AmbientBase;
    float3 shadowTint = float3(0.42, 0.45, 0.54);
    float3 inkFactor = lerp(shadowTint, float3(1.0, 1.0, 1.0), band);
    float3 litLight = lightColor + ambientBase;
    float3 litColor = albedo * (inkFactor * lightColor + ambientBase);
    if (isStage)
        litColor += MdaV2ComputeStageRayGiBounce(gi, albedo, float3(band, band, band));
    else
        litColor = MdaV2ApplyCharacterRayGiAndAo(drawData, gi, albedo, litColor, litLight, inkFactor);

    if (isFace && hairOnFaceVis < 0.999)
        litColor = MdaV2ApplyWarmHairShadowTint(litColor, albedo, max(lightColor, ambientBase), hairOnFaceVis);

    float3 nativePaletteBudget = isStage
        ? float3(-1.0, -1.0, -1.0)
        : MdaV2ComputeNativePaletteBudget(drawData, matFlags, albedo, litLight, litColor, inkFactor);

    float luma = dot(litColor, float3(0.2126, 0.7152, 0.0722));
    float4 lutRow1 = MdaV2SamplePluginTex2D(drawData, 0u, MDA_SAMPLER_LINEAR_CLAMP, CustomInkClampLutUv(saturate(luma), 1), float4(smoothstep(0.30, 0.88, luma), 1.0, 0.0, 1.0));
    float washWeight = saturate(lutRow1.r * (0.35 + 0.65 * abs(shadingN.y)));
    litColor *= lerp(float3(1.0, 1.0, 1.0), inkPaperTint, washWeight * 0.45);

    if (!isStage)
    {
        float vdotn = saturate(abs(dot(shadingN, sIn.ViewDir)));
        float grazing = 1.0 - vdotn;
        float4 lutRow2 = MdaV2SamplePluginTex2D(drawData, 0u, MDA_SAMPLER_LINEAR_CLAMP, CustomInkClampLutUv(grazing, 2), float4(smoothstep(0.55, 0.94, grazing), 1.0, 0.0, 1.0));
        float4 lutRow3 = MdaV2SamplePluginTex2D(drawData, 0u, MDA_SAMPLER_LINEAR_CLAMP, CustomInkClampLutUv(grazing, 3), float4(smoothstep(0.68, 0.88, grazing), 1.0, 1.0, 1.0));

        float stipple = 1.0 + ((float)(sIn.PrimitiveId & 15u) / 15.0 - 0.5) * 0.08 * lutRow2.g;
        float inkMask = saturate(lutRow2.r * inkEdgeStrength * stipple);
        float3 sumiInkLinear = float3(0.008, 0.006, 0.011);
        litColor = lerp(litColor, sumiInkLinear, inkMask * 0.82);

        float rimStrength = rimIntensity;
#ifdef INK_RIM_ACCENT
        rimStrength *= (1.0 + accentBoost);
#endif
        float rimMask = lutRow3.r * max(rimStrength, 0.0);
        float3 rimTint = lerp(inkPaperTint, float3(0.72, 0.87, 1.0), 0.35);
        litColor += rimTint * rimMask * (0.28 + 0.72 * litColor);
    }

    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(
        drawData, sIn.WorldPosition, shadingN, albedo, isFace || isEye, isStage, nativePaletteBudget);
    float3 finalHdr = SanitizeHdr(litColor + multiLight + max(drawData.EmissionAndCutoff.rgb, 0.0));

    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = shadingN;
    sOut.Roughness = isHair ? 0.55 : 0.75;
    sOut.ReactiveMask = saturate(max(drawData.ReactiveAndPolicy.x, isEye ? 0.65 : 0.0));
    sOut.AoWeight = drawData.ReactiveAndPolicy.y;
    return sOut;
}
