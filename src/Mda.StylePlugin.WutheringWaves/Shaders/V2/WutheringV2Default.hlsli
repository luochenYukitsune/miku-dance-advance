// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "WutheringV2Common.hlsli"

// Wuthering Waves V2 Default Cel Surface (Raw NdotL Wide Smoothstep, Self-Mul Shadow Depth, Full-Strength Dual Golden-Amber Terminator)
// Plugin constants (80 bytes, backward-compatible with 64-byte fallback):
//   [0]  StyleParams0: shadowStrength, shadowValueLinear, shadowHue, warmStrength
//   [16] StyleParams1: saturation, contrast, brightness, wideTransitionWidth
//   [32] ShadowTintAndThresh: shadowTintLinear.rgb, threshold
//   [48] WarmColorAndFace: warmColorLinear.rgb, faceNormalStrength
//   [64] TreatmentParams: valueContrast, shadeGamma, hairHighlightStrength, hairHighlightWidth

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
    bool isSkinOrFace = isFace || (role == MDA_ROLE_SKIN);

    // Evaluate screen-space derivatives and analytical 2D FaceSDF cel lighting in unconditional, non-divergent flow BEFORE clip() / branches
    // so screen-space derivatives remain well-defined across every 2x2 pixel quad.
    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);
    float2 uvDx = ddx(sIn.Uv);
    float2 uvDy = ddy(sIn.Uv);
    float3 lightDir = WutheringV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float animeFaceCelLit = WutheringV2EvaluateFaceDimensionalLit(drawData, sIn.WorldPosition, lightDir);

    bool hasPluginCb = drawData.PluginBufferMeta.x != MDA_INVALID_RESOURCE && drawData.PluginBufferMeta.y >= 64u;
    bool hasTreatmentCb = drawData.PluginBufferMeta.x != MDA_INVALID_RESOURCE && drawData.PluginBufferMeta.y >= 80u;
    float4 p0 = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 p1 = MdaV2LoadPluginFloat4(drawData, 16u);
    float4 p2 = MdaV2LoadPluginFloat4(drawData, 32u);
    float4 p3 = MdaV2LoadPluginFloat4(drawData, 48u);
    float4 p4 = hasTreatmentCb ? MdaV2LoadPluginFloat4(drawData, 64u) : float4(0.0, 1.0, 0.0, 0.30);

    float shadowStrength = hasPluginCb ? saturate(p0.x) : 1.0;
    float shadowValueLin = hasPluginCb ? clamp(p0.y, 0.04, 1.0) : 0.275;
    float shadowHue = hasPluginCb ? saturate(p0.z) : 0.90;
    float warmStrength = hasPluginCb ? saturate(p0.w) : 0.72;
    float saturation = hasPluginCb ? max(p1.x, 0.0) : 1.10;
    float contrast = hasPluginCb ? p1.y : 0.10;
    float brightness = hasPluginCb ? max(p1.z, 0.05) : 1.10;
    float transitionWidth = hasPluginCb ? max(p1.w, 1e-4) : 0.30;
    float3 shadowTint = (hasPluginCb && dot(p2.rgb, p2.rgb) > 1e-4) ? p2.rgb : float3(0.83, 0.71, 0.95);
    float threshold = (hasPluginCb && p2.w > 0.0) ? p2.w : 0.5;
    float3 warmColor = (hasPluginCb && dot(p3.rgb, p3.rgb) > 1e-4) ? p3.rgb : float3(1.0, 0.69, 0.42);
    float valueContrast = hasTreatmentCb ? p4.x : (isHair ? 0.088 : ((isFace || isEye || isStage) ? 0.0 : 0.112));
    float shadeGamma = hasTreatmentCb ? max(p4.y, 0.25) : (isHair ? 1.25 : ((isFace || isEye || isStage) ? 1.0 : 1.35));
    float hairHlStrength = hasTreatmentCb ? max(p4.z, 0.0) : (isHair ? 0.12 : 0.0);
    float hairHlWidth = hasTreatmentCb ? clamp(p4.w, 0.06, 0.55) : 0.30;

    float3 geoN = WutheringV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && drawData.ReactiveAndPolicy.w > 0.5 && dot(geoN, sIn.ViewDir) < 0.0)
        geoN = -geoN;

    float4 albedoSample = MdaV2SampleLinearAlbedo(drawData, sIn.Uv, sIn.VertexColor);
    float sphereAlpha = 1.0;
    float3 albedo = albedoSample.rgb;
    if ((matFlags & MDA_MAT_SPHERE_MULTIPLY) != 0u)
        albedo = MdaV2ApplySphereMap(drawData, albedo, geoN, sphereAlpha);
    float3 nativeAlbedo = albedo;
    float subTexAlpha = 1.0;
    if ((matFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
    {
        albedo = MdaV2ApplySubTexture(drawData, albedo, sIn.AdditionalUv, subTexAlpha);
        if ((matFlags & MDA_MAT_SUB_TEXTURE_MULTIPLY) != 0u)
            nativeAlbedo = albedo;
    }
    float alpha = saturate(albedoSample.a * sphereAlpha * subTexAlpha);
    if (!isStage && !isFace && !isEye)
    {
        albedo = WutheringV2ApplyTreatmentAlbedo(albedo, valueContrast);
        if ((matFlags & MDA_MAT_SUB_TEXTURE_ADD) == 0u)
            nativeAlbedo = albedo;
    }

    float3 lightColor = max(g_PrimaryLightColorAndFloor.rgb, 0.0) * max(g_PrimaryLightDirAndStrength.w, 0.0);
    if (!isStage)
        lightColor = MdaV2ResolveCharacterPrimaryLight(lightColor, isFace || isEye);

    float3 shadingN = geoN;
    if (isFace && drawData.FaceBasisForward.w > 1e-4)
        shadingN = MdaV2BlendFaceSphereNormal(sIn.WorldPosition, geoN, drawData.FaceCenterWorld.xyz, drawData.FaceBasisForward.w);

    float hairOnFaceVis = 1.0;
    float shadowVis = WutheringV2EvalPrimaryShadow(
        sIn, drawData, geoN, shadingN, lightDir, isFace, isEye, isStage, worldDx, worldDy, hairOnFaceVis);
    MdaV2ClipGeometricCoverage(drawData, alpha, sIn.WorldNormal);
    alpha = MdaV2ApplySubTextureToonAlpha(drawData, alpha, matFlags, dot(geoN, lightDir), shadowVis);

    float rawNdotL = dot(shadingN, lightDir);
    float rawBandLit;
    float litFactor;
    if (isFace)
    {
        float celLit = animeFaceCelLit * shadowVis;
        if (drawData.StylizedLightParams.z > 0.5 && drawData.StylizedFaceLightDir.w > 0.5)
        {
            float3 flDir = WutheringV2SafeNormalize(drawData.StylizedFaceLightDir.xyz, -g_CameraForwardAndNear.xyz);
            float headDirLit = saturate(dot(flDir, lightDir));
            litFactor = lerp(celLit, max(celLit, headDirLit * shadowVis), saturate(drawData.StylizedLightParams.y) * 0.55);
        }
        else
        {
            litFactor = celLit;
        }
        rawBandLit = litFactor;
    }
    else if (isEye)
    {
        // Keep eyes/brows/lashes luminous across front and side light without muddying sclera or iris,
        // while softly grounding them into overhanging stage/building CSM shadows.
        litFactor = smoothstep(0.10, 0.35, saturate(rawNdotL * 0.45 + 0.65)) * shadowVis;
        rawBandLit = litFactor;
    }
    else if (isStage)
    {
        rawBandLit = saturate(rawNdotL) * shadowVis;
        litFactor = rawBandLit;
    }
    else
    {
        // Wuthering Waves signature wide sculpted raw-NdotL smoothstep + Treatment ShadeGamma
        rawBandLit = WutheringV2RawLightResponse(rawNdotL, shadowVis, threshold, transitionWidth, 1.0, 1.0);
        litFactor = pow(saturate(rawBandLit), shadeGamma);
    }

    MdaV2GiContext gi = MdaV2BeginRayGiAmbient(drawData, shadingN, sIn.ScreenUv, !isStage, isStage, matFlags);
    float3 lowFreqAmbient = gi.LowFreqAmbient;
    float3 ambientBase = gi.AmbientBase;

    float3 directColor;
    float3 nativePaletteBudget = float3(-1.0, -1.0, -1.0);
    if (isStage)
    {
        bool isPhysicalStage = (matFlags & MDA_MAT_PHYSICAL_STAGE) != 0u;
        bool usePmxToon = (matFlags & MDA_MAT_USE_PMX_TOON_RAMP) != 0u;
        float stageNdotL = saturate(rawNdotL);
        float3 directRamp = (usePmxToon && !isPhysicalStage)
            ? (MdaV2SampleToonRamp(drawData, stageNdotL) * smoothstep(0.0, 0.15, stageNdotL))
            : float3(stageNdotL, stageNdotL, stageNdotL);
        float hemi = saturate(shadingN.y * 0.5 + 0.5);
        float3 giDirect = MdaV2ComputeStageRayGiBounce(gi, albedo, directRamp);
        directColor = albedo * (lightColor * 1.55 * directRamp * shadowVis + ambientBase * lerp(0.65, 1.0, hemi)) + giDirect;
    }
    else
    {
        // Wuthering Waves Two-Zone Cel Shadow: rich self-multiplied shadow + ShadowHue chroma boost
        float3 toonShadow = MdaV2SampleToonRamp(drawData, 0.0);
        float3 chromaBoost = WutheringV2ShadowChromaBoost(albedo, isFace ? shadowHue * 0.45 : (isEye ? shadowHue * 0.35 : shadowHue));
        float3 effectiveShadowTint;
        float effectiveShadowDepth;
        if (isFace)
        {
            // Clear luminous warm-peach anime face shadow (zero violet-gray cast)
            effectiveShadowTint = float3(0.98, 0.77, 0.72);
            effectiveShadowDepth = lerp(shadowValueLin, 0.58, 0.75);
        }
        else if (isSkinOrFace)
        {
            effectiveShadowTint = lerp(shadowTint, float3(1.0, 0.84, 0.78), 0.75);
            effectiveShadowDepth = lerp(shadowValueLin, 0.48, 0.58);
        }
        else if (isHair)
        {
            effectiveShadowTint = lerp(shadowTint, float3(0.94, 0.93, 0.97), 0.50);
            effectiveShadowDepth = lerp(shadowValueLin, 0.44, 0.55);
        }
        else if (isEye)
        {
            // Keep sclera clean and iris vibrant when softly grounded into building/stage CSM shadows
            effectiveShadowTint = lerp(shadowTint, float3(0.94, 0.93, 0.98), 0.65);
            effectiveShadowDepth = lerp(shadowValueLin, 0.42, 0.55);
        }
        else
        {
            effectiveShadowTint = lerp(shadowTint, float3(0.94, 0.90, 0.96), 0.35);
            effectiveShadowDepth = lerp(shadowValueLin, 0.38, 0.50);
        }
        float3 styleShadow = effectiveShadowTint * effectiveShadowDepth;

        if (!isSkinOrFace && !isEye)
        {
            // Self-multiplied velvety shadow richness (clamped to avoid crushing dark hats or mint hair)
            float3 baseSrgb = LinearToSrgbExact(saturate(albedo));
            float peak = max(baseSrgb.r, max(baseSrgb.g, baseSrgb.b));
            if (peak > 1e-4)
            {
                float3 squared = lerp(baseSrgb, baseSrgb * baseSrgb, saturate(peak + 0.5));
                float sqPeak = max(squared.r, max(squared.g, squared.b));
                float targetVal = lerp(sqPeak, peak, 0.35);
                float3 selfMul = sqPeak > 1e-4 ? squared * (targetVal / sqPeak) : squared;
                float3 ratioSrgb = float3(
                    baseSrgb.r > 1e-4 ? selfMul.r / baseSrgb.r : 1.0,
                    baseSrgb.g > 1e-4 ? selfMul.g / baseSrgb.g : 1.0,
                    baseSrgb.b > 1e-4 ? selfMul.b / baseSrgb.b : 1.0);
                float3 ratioLin = max(SrgbToLinearExact(saturate(ratioSrgb)), float3(0.55, 0.55, 0.55));
                styleShadow *= lerp(float3(1.0, 1.0, 1.0), ratioLin, 0.22);
            }
        }

        float envTintWeight = isFace ? 0.22 : 0.65;
        float3 envShadowChroma = lerp(float3(1.0, 1.0, 1.0),
            max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
            g_AmbientTintAndStrength.w * envTintWeight);
        float3 styledShadow = max(chromaBoost * styleShadow * envShadowChroma, float3(0.04, 0.035, 0.045));
        float3 celShadow = lerp(toonShadow * envShadowChroma, styledShadow, saturate(shadowStrength));

        float3 litLight = max(lightColor * 1.05, ambientBase);
        float3 giToonRef = shadowStrength > 1e-4 ? min(toonShadow, celShadow) : toonShadow;
        directColor = albedo * WutheringV2ComposeTwoZoneCel(lightColor, celShadow, ambientBase, litFactor);
        directColor = MdaV2ApplyCharacterRayGiAndAo(drawData, gi, albedo, directColor, litLight, giToonRef);

        // Warm peach-rose Hair-on-Face shadow tint on Face (attenuated in deep stage/cheek shadow so bangs never double-darken)
        float effectiveHairVis = lerp(1.0, hairOnFaceVis, smoothstep(0.18, 0.50, litFactor));
        if (isFace && effectiveHairVis < 0.999)
        {
            directColor = MdaV2ApplyWarmHairShadowTint(directColor, albedo, max(lightColor * 0.95, ambientBase), effectiveHairVis);
        }

        // Wuthering Waves C1-smooth dual-layer warm-amber terminator band (driven by NdotL transition gated by shadowVis,
        // attenuated gently on hair so pale green/pink hair avoids dirty yellow-green overlay patches)
        if (!isFace && !isEye && warmStrength > 1e-4)
        {
            float t = saturate(WutheringV2RawLightResponse(rawNdotL, 1.0, threshold, transitionWidth, 1.0, 1.0));
            float sunShadowGate = smoothstep(0.22, 0.58, shadowVis);
            float hairBandAtten = isHair ? 0.28 : 1.0;
            float warmGate = saturate(warmStrength) * sunShadowGate * hairBandAtten * smoothstep(0.0, 0.16, t) * (1.0 - smoothstep(0.90, 1.0, t));
            float halfLambert = saturate(rawNdotL * 0.5 + 0.5);
            float coreTermBand = (1.0 - smoothstep(0.0, 0.09, abs(halfLambert - threshold))) * sunShadowGate * hairBandAtten;

            float peakLin = max(directColor.r, max(directColor.g, directColor.b));
            if ((warmGate > 1e-4 || coreTermBand > 1e-4) && peakLin > 1e-5)
            {
                float hdrScale = max(peakLin, 1.0);
                float3 srgb = LinearToSrgbExact(directColor / hdrScale);
                float3 warmSrgb = LinearToSrgbExact(saturate(warmColor));

                if (coreTermBand > 1e-4)
                    srgb *= lerp(float3(1.0, 1.0, 1.0), warmSrgb, saturate(warmStrength) * coreTermBand * 0.80);

                if (warmGate > 1e-4)
                {
                    float bellA = smoothstep(0.0, 0.5, t) * (1.0 - smoothstep(0.5, 1.0, t));
                    float3 bandA = lerp(float3(1.0, 1.0, 1.0), float3(1.0, 0.86, 0.66), bellA);
                    float3 warmBias = lerp(float3(1.0, 1.0, 1.0), warmSrgb, 0.42);
                    float warmOverlayGate = warmGate * smoothstep(0.48, 0.72, t);
                    if (warmOverlayGate > 1e-4)
                    {
                        float3 bandB = lerp(float3(0.68, 0.65, 0.63), float3(1.0, 0.84, 0.64), smoothstep(0.76, 0.90, t));
                        bandB = lerp(bandB, float3(1.0, 1.0, 1.0), smoothstep(0.90, 1.0, t));
                        bandB = saturate(bandB * warmBias);
                        float3 lowOv = 2.0 * srgb * bandB;
                        float3 highOv = 1.0 - 2.0 * (1.0 - srgb) * (1.0 - bandB);
                        float3 overlaid = float3(
                            srgb.r < 0.5 ? lowOv.r : highOv.r,
                            srgb.g < 0.5 ? lowOv.g : highOv.g,
                            srgb.b < 0.5 ? lowOv.b : highOv.b);
                        srgb = lerp(srgb, saturate(overlaid), warmOverlayGate * 0.30);
                    }
                    srgb = saturate(srgb * lerp(float3(1.0, 1.0, 1.0), bandA * warmBias, warmGate * 0.58));
                }
                directColor = max(SrgbToLinearExact(saturate(srgb)) * hdrScale, 0.0);
            }
        }
        float faceTermStrength = isFace ? (g_LightingFeedback.y * 0.24 * smoothstep(0.22, 0.65, shadowVis)) : 0.0;
        float effectiveHueShift = (isEye || isFace) ? 0.0 : (g_LightingFeedback.z * 0.20);
        directColor = MdaV2ApplyTerminatorAndShadowHue(
            directColor, albedo, litFactor, faceTermStrength, effectiveHueShift, isSkinOrFace);
        nativePaletteBudget = MdaV2ComputeNativePaletteBudget(
            drawData, matFlags, albedo, litLight, directColor, giToonRef);
    }

    // Specular (silky Kajiya-Kay hair + soft bounded cel specular + Sphere-Add accents)
    float3 specContrib = float3(0.0, 0.0, 0.0);
    float directPeak = max(directColor.r, max(directColor.g, directColor.b));
    float3 halfVec = WutheringV2SafeNormalize(lightDir + sIn.ViewDir, shadingN);
    if (isHair)
    {
        float hairStrength = max(g_LightingFeedback.w * 0.65, hairHlStrength);
        float3 rawHairSpec = MdaV2EvaluateHairAnisotropicSpecular(
            sIn.WorldPosition, shadingN, lightDir, sIn.ViewDir,
            albedo, drawData.SpecularAndPower.rgb, hairStrength, litFactor, clamp(hairHlWidth * 1.4, 0.18, 0.55),
            drawData.FaceCenterWorld.xyz, worldDx, worldDy, uvDx, uvDy);
        rawHairSpec *= lightColor;
        specContrib = MdaV2ApplyBoundedHairSpecular(directColor, rawHairSpec, shadowVis);
    }
    else if (!isFace && !isEye)
    {
        if (isStage)
        {
            float specRaw = pow(saturate(dot(shadingN, halfVec)), max(drawData.SpecularAndPower.w, 1.0));
            specContrib = drawData.SpecularAndPower.rgb * lightColor * (specRaw * litFactor);
            specContrib += MdaV2EvaluateStylizedSphereAddSpecular(drawData, shadingN, sIn.ViewDir, halfVec, lightColor, litFactor, directPeak);
        }
        else
        {
            float specHeadroom = (role == MDA_ROLE_METAL) ? 1.0 : lerp(0.28, 1.0, saturate(1.14 - directPeak));
            float roleSpecScale = (role == MDA_ROLE_SKIN) ? 0.25 : 1.0;
            specContrib = WutheringV2BoundedSpecular(shadingN, halfVec, drawData.SpecularAndPower.rgb, drawData.SpecularAndPower.w, litFactor)
                * lightColor * (specHeadroom * roleSpecScale);
            specContrib += MdaV2EvaluateStylizedSphereAddSpecular(drawData, shadingN, sIn.ViewDir, halfVec, lightColor, litFactor, directPeak);
        }
    }

    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(
        drawData, sIn.WorldPosition, shadingN, nativeAlbedo, isFace || isEye, isStage, nativePaletteBudget);
    float3 litSum = isStage
        ? (directColor + specContrib + multiLight)
        : WutheringV2ApplyLinearGrade(directColor + specContrib + multiLight, saturation, contrast, brightness, isFace);
    if (!sIn.IsFrontFace && !isStage && shadowStrength > 0.0)
        litSum *= 0.72;
    float3 finalHdr = SanitizeHdr(litSum + max(drawData.EmissionAndCutoff.rgb, 0.0));

    float terminatorReact = !isStage ? saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.42 : 0.0;
    float reactive = saturate(max(drawData.ReactiveAndPolicy.x, terminatorReact));
    if (isEye) reactive = max(reactive, 0.65);

    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = shadingN;
    sOut.Roughness = (role == MDA_ROLE_METAL) ? 0.28 : 0.74;
    sOut.ReactiveMask = reactive;
    sOut.AoWeight = drawData.ReactiveAndPolicy.y;
    return sOut;
}
