// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "StarRailV2Common.hlsli"

// Honkai: Star Rail V2 Default Cel Surface (FP16 Linear HDR, Two-Zone Cel, PCSM+CSM+8-tap Hair-on-Face, Continuous Crown Hair)
// Plugin constants (80 bytes, backward-compatible with 64-byte fallback):
//   [0]  StyleParams0: shadowStrength, shadowValueLinear, shadowHue, warmStrength
//   [16] StyleParams1: saturation, contrast, brightness, transitionWidth
//   [32] ShadowTintAndThresh: shadowTintLinear.rgb, threshold
//   [48] WarmColorAndFace: warmColorLinear.rgb, faceNormalStrength
//   [64] TreatmentParams: valueContrast, shadeGamma, hairHighlightStrength, hairHighlightWidth

MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput sIn, DrawConstantsData drawData)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);
    float2 uvDx = ddx(sIn.Uv);
    float2 uvDy = ddy(sIn.Uv);
    float3 lightDir = StarRailV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float animeFaceCelLit = StarRailV2EvaluateFaceDimensionalLit(drawData, sIn.WorldPosition, lightDir);

    uint role = sIn.SemanticRole;
    uint semFlags = sIn.SemanticFlags;
    uint matFlags = sIn.MaterialFlags;

    bool isStage = (role == MDA_ROLE_STAGE) || ((semFlags & MDA_SEM_IS_CHARACTER) == 0u);
    bool isFace = (role == MDA_ROLE_FACE);
    bool isEye = (role == MDA_ROLE_EYE) || (role == MDA_ROLE_EYEBROW) || (role == MDA_ROLE_EYELASH);
    bool isHair = (role == MDA_ROLE_HAIR);
    bool isSkinOrFace = isFace || (role == MDA_ROLE_SKIN);

    bool hasPluginCb = drawData.PluginBufferMeta.x != MDA_INVALID_RESOURCE && drawData.PluginBufferMeta.y >= 64u;
    bool hasTreatmentCb = drawData.PluginBufferMeta.x != MDA_INVALID_RESOURCE && drawData.PluginBufferMeta.y >= 80u;
    float4 p0 = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 p1 = MdaV2LoadPluginFloat4(drawData, 16u);
    float4 p2 = MdaV2LoadPluginFloat4(drawData, 32u);
    float4 p3 = MdaV2LoadPluginFloat4(drawData, 48u);
    float4 p4 = hasTreatmentCb ? MdaV2LoadPluginFloat4(drawData, 64u) : float4(0.0, 1.0, 0.0, 0.12);

    float shadowStrength = hasPluginCb ? saturate(p0.x) : 1.0;
    float shadowValueLin = hasPluginCb ? clamp(p0.y, 0.04, 1.0) : 0.196;
    float shadowHue = hasPluginCb ? saturate(p0.z) : 0.96;
    float warmStrength = hasPluginCb ? saturate(p0.w) : 0.40;
    float saturation = hasPluginCb ? max(p1.x, 0.0) : 1.18;
    float contrast = hasPluginCb ? p1.y : 0.14;
    float brightness = hasPluginCb ? max(p1.z, 0.05) : 1.22;
    float transitionWidth = hasPluginCb ? max(p1.w, 0.005) : 0.05;
    float3 shadowTint = (hasPluginCb && dot(p2.rgb, p2.rgb) > 1e-4) ? p2.rgb : float3(0.60, 0.69, 1.0);
    float threshold = (hasPluginCb && p2.w > 0.0) ? p2.w : 0.5;
    float3 warmColor = (hasPluginCb && dot(p3.rgb, p3.rgb) > 1e-4) ? p3.rgb : float3(1.0, 0.48, 0.28);
    float valueContrast = hasTreatmentCb ? p4.x : (isHair ? 0.067 : ((isFace || isEye || isStage) ? 0.0 : 0.134));
    float shadeGamma = hasTreatmentCb ? max(p4.y, 0.25) : (isHair ? 1.40 : ((isFace || isEye || isStage) ? 1.0 : 1.65));
    float hairHlStrength = hasTreatmentCb ? max(p4.z, 0.0) : (isHair ? 0.40 : 0.0);
    float hairHlWidth = hasTreatmentCb ? clamp(p4.w, 0.04, 0.50) : 0.08;

    // 1. Flip double-sided geometry normal BEFORE sphere-map sampling + linear albedo
    float3 geoN = StarRailV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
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
        albedo = StarRailV2ApplyTreatmentAlbedo(albedo, valueContrast);
        if ((matFlags & MDA_MAT_SUB_TEXTURE_ADD) == 0u)
            nativeAlbedo = albedo;
    }

    float lightStrength = max(g_PrimaryLightDirAndStrength.w, 0.0);
    float3 lightColor = max(g_PrimaryLightColorAndFloor.rgb, 0.0) * lightStrength;
    if (!isStage)
        lightColor = MdaV2ResolveCharacterPrimaryLight(lightColor, isFace || isEye);

    // 2. Shading normal with Sphere-Normal blend for ordinary PMX Face

    float3 shadingN = geoN;
    if (isFace && drawData.FaceBasisForward.w > 1e-4)
        shadingN = MdaV2BlendFaceSphereNormal(sIn.WorldPosition, geoN, drawData.FaceCenterWorld.xyz, drawData.FaceBasisForward.w);

    // 3. Mature Four-Layer Shadows (PCSM∩CSM for characters, CSM∩PCSM for stages, 8-tap Hair-on-Face)
    float hairOnFaceVis = 1.0;
    float shadowVis = StarRailV2EvalPrimaryShadow(
        sIn, drawData, geoN, shadingN, lightDir, isFace, isEye, isStage, worldDx, worldDy, hairOnFaceVis);
    MdaV2ClipGeometricCoverage(drawData, alpha, sIn.WorldNormal);
    alpha = MdaV2ApplySubTextureToonAlpha(drawData, alpha, matFlags, dot(geoN, lightDir), shadowVis);

    float rawNdotL = dot(shadingN, lightDir);
    float litFactor;
    if (isFace)
    {
        float celLit = animeFaceCelLit * shadowVis;
        if (drawData.StylizedLightParams.z > 0.5 && drawData.StylizedFaceLightDir.w > 0.5)
        {
            float3 flDir = StarRailV2SafeNormalize(drawData.StylizedFaceLightDir.xyz, -g_CameraForwardAndNear.xyz);
            float headDirLit = saturate(dot(flDir, lightDir));
            litFactor = lerp(celLit, max(celLit, headDirLit * shadowVis), saturate(drawData.StylizedLightParams.y) * 0.55);
        }
        else
        {
            litFactor = celLit;
        }
    }
    else if (isEye)
    {
        // Keep eyes/brows/lashes luminous across front and side light without muddying sclera or iris,
        // while softly grounding them into overhanging stage/building CSM shadows.
        litFactor = smoothstep(0.10, 0.35, saturate(rawNdotL * 0.45 + 0.65)) * shadowVis;
    }
    else if (isStage)
    {
        litFactor = saturate(rawNdotL) * shadowVis;
    }
    else
    {
        // StarRail signature crisp hard cel step shaped by per-role Treatment ShadeGamma
        float baseLit = StarRailV2LightResponse(rawNdotL, shadowVis, threshold, transitionWidth, 1.0, 1.0);
        litFactor = pow(saturate(baseLit), shadeGamma);
    }

    // 4. Low-frequency chromatic scene ambient + RayGI (NEVER realistic specular IBL on characters!)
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
        // 5. StarRail Two-Zone Cel Shadow:
        //    - Saturated anime shadow via ShadowHue chroma boost (never muddy gray!)
        //    - Warm peachy skin shadows vs iconic deep cool blue-violet cloth shadows
        //    - Clean chromatic scene-ambient shadow integration (NO anti-shadow additive ambient!)
        float3 toonShadow = MdaV2SampleToonRamp(drawData, 0.0);
        float3 chromaBoost = StarRailV2ShadowChromaBoost(albedo, isFace ? shadowHue * 0.45 : (isEye ? shadowHue * 0.35 : shadowHue));

        float3 shadowColor = shadowTint * shadowValueLin;
        if (isFace)
        {
            // Clear luminous warm-peach anime face shadow (zero cool-violet gray cast)
            float faceDepth = lerp(shadowValueLin, 0.60, 0.78);
            shadowColor = float3(0.96, 0.74, 0.72) * faceDepth;
        }
        else if (isSkinOrFace)
        {
            float3 warmSkinTint = lerp(shadowTint, float3(1.0, 0.82, 0.78), 0.80);
            float skinDepth = lerp(shadowValueLin, 0.50, 0.62);
            shadowColor = warmSkinTint * skinDepth * float3(1.06, 0.99, 0.95);
        }
        else if (isHair)
        {
            // Keep pastel/saturated hair shadows clear and luminous without crushing mint greens or pinks
            float3 hairTint = lerp(shadowTint, float3(0.88, 0.92, 1.00), 0.55);
            float hairDepth = lerp(shadowValueLin, 0.44, 0.65);
            shadowColor = hairTint * hairDepth;
        }
        else if (isEye)
        {
            // Keep sclera clean and iris vibrant when softly grounded into building/stage CSM shadows
            float3 eyeTint = lerp(shadowTint, float3(0.92, 0.94, 1.00), 0.72);
            float eyeDepth = lerp(shadowValueLin, 0.42, 0.60);
            shadowColor = eyeTint * eyeDepth;
        }
        else
        {
            // Signature StarRail cool blue-violet cloth shadow vs warm skin Toon detection.
            // ToonShadowColorAndSharp.rgb is already linear, so use a perceptual-equivalent 0.50 exponent
            // blended with neutral to avoid double-gamma cobalt collapse on white cloth or dark hats.
            float3 toonRef = max(drawData.ToonShadowColorAndSharp.rgb, float3(0.02, 0.02, 0.02));
            float toonPeak = max(toonRef.r, max(toonRef.g, toonRef.b));
            float3 toonHue = saturate(toonRef / max(toonPeak, 1e-4));
            float warmSkin = saturate((toonHue.r - toonHue.b - 0.025) / 0.06);
            float3 warmSkinLift = float3(1.12, 1.01, 0.92) * lerp(1.0, 1.32, warmSkin);
            float3 coolClothShift = lerp(float3(1.0, 1.0, 1.0), pow(max(toonHue, 1e-3), 0.50), 0.55) * float3(0.90, 0.94, 1.08);
            float3 targetShift = lerp(coolClothShift, warmSkinLift, warmSkin);
            float clothDepth = lerp(shadowValueLin, 0.44, 0.55);
            shadowColor = shadowTint * clothDepth * targetShift;
        }

        float envTintWeight = isFace ? 0.22 : 0.65;
        float3 envShadowChroma = lerp(float3(1.0, 1.0, 1.0),
            max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
            g_AmbientTintAndStrength.w * envTintWeight);
        float3 styledShadow = max(chromaBoost * shadowColor * envShadowChroma, float3(0.03, 0.03, 0.04));
        float3 celShadow = lerp(toonShadow * envShadowChroma, styledShadow, saturate(shadowStrength));

        float3 litLight = max(lightColor * 1.05, ambientBase);
        float3 giToonRef = shadowStrength > 1e-4 ? min(toonShadow, celShadow) : toonShadow;
        directColor = albedo * StarRailV2ComposeTwoZoneCel(lightColor, celShadow, ambientBase, litFactor);
        directColor = MdaV2ApplyCharacterRayGiAndAo(drawData, gi, albedo, directColor, litLight, giToonRef);

        // Gentle StarRail porcelain face floor preserving crisp two-zone warm-peach cel shadow under direct sunlight
        float effectiveHairVis = lerp(1.0, hairOnFaceVis, smoothstep(0.18, 0.50, litFactor));
        if (isFace && shadowStrength > 0.0)
        {
            float3 faceSoftFloor = albedo * max(lightColor, ambientBase) * float3(0.56, 0.48, 0.46);
            directColor = lerp(directColor, max(directColor, faceSoftFloor), 0.14 * effectiveHairVis * smoothstep(0.18, 0.85, shadowVis));
        }

        // Warm peach-rose Hair-on-Face shadow tint on Face (attenuated in deep stage/cheek shadow so bangs never double-darken)
        if (isFace && effectiveHairVis < 0.999)
        {
            directColor = MdaV2ApplyWarmHairShadowTint(directColor, albedo, max(lightColor * 0.95, ambientBase), effectiveHairVis);
        }

        // Crisp StarRail warm subsurface terminator band + global shadow hue shift
        // On Face, bind the subsurface rim strictly to the two-zone cel boundary; Eyes stay spotless.
        float halfLambert = saturate(rawNdotL * 0.5 + 0.5);
        float sunShadowGate = smoothstep(0.22, 0.65, shadowVis);
        float ndotlTerm = (1.0 - smoothstep(0.0, 0.08, abs(halfLambert - threshold))) * sunShadowGate;
        float termBand = isEye
            ? 0.0
            : (isFace
                ? saturate(1.0 - abs(litFactor - 0.5) * 4.5) * 0.24 * sunShadowGate
                : ndotlTerm);
        float effectiveWarm = saturate(max(warmStrength, g_LightingFeedback.y * 0.65)) * (isHair ? 0.55 : 1.0);
        if (termBand > 1e-4 && effectiveWarm > 1e-4)
        {
            float3 warmSrgb = LinearToSrgbExact(saturate(warmColor));
            float3 warmTintLin = SrgbToLinearExact(lerp(float3(1.0, 1.0, 1.0), warmSrgb, termBand * effectiveWarm * 0.68));
            directColor *= warmTintLin;
        }
        float effectiveHueShift = (isEye || isFace) ? 0.0 : (g_LightingFeedback.z * 0.20);
        directColor = MdaV2ApplyTerminatorAndShadowHue(
            directColor, albedo, litFactor, 0.0, effectiveHueShift, isSkinOrFace);
        nativePaletteBudget = MdaV2ComputeNativePaletteBudget(
            drawData, matFlags, albedo, litLight, directColor, giToonRef);
    }

    // 6. Specular & Stylized Additive Sphere Map accents (silky Kajiya-Kay hair + dual-layer cel cloth specular)
    float3 specContrib = float3(0.0, 0.0, 0.0);
    float directPeak = max(directColor.r, max(directColor.g, directColor.b));
    float3 halfVec = StarRailV2SafeNormalize(lightDir + sIn.ViewDir, shadingN);
    if (isHair)
    {
        float hairStrength = max(g_LightingFeedback.w, hairHlStrength);
        float3 rawHairSpec = MdaV2EvaluateHairAnisotropicSpecular(
            sIn.WorldPosition, shadingN, lightDir, sIn.ViewDir,
            albedo, drawData.SpecularAndPower.rgb, hairStrength, litFactor, clamp(hairHlWidth * 2.2, 0.14, 0.45),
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
            specContrib = StarRailV2AuthoredSpecular(shadingN, halfVec, drawData.SpecularAndPower.rgb, drawData.SpecularAndPower.w, litFactor)
                * lightColor * (specHeadroom * roleSpecScale);
            specContrib += MdaV2EvaluateStylizedSphereAddSpecular(drawData, shadingN, sIn.ViewDir, halfVec, lightColor, litFactor, directPeak);
        }
    }

    // 7. Additional Scene Native Lights with Toon Multi-Light Banding & Clamp
    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(
        drawData, sIn.WorldPosition, shadingN, nativeAlbedo, isFace || isEye, isStage, nativePaletteBudget);

    // 8. Perceptual pigment grade + backface darkening + HDR emission
    float3 litSum = isStage
        ? (directColor + specContrib + multiLight)
        : StarRailV2ApplyLinearGrade(directColor + specContrib + multiLight, saturation, contrast, brightness, isFace);
    if (!sIn.IsFrontFace && !isStage && shadowStrength > 0.0)
        litSum *= 0.72;
    float3 finalHdr = SanitizeHdr(litSum + max(drawData.EmissionAndCutoff.rgb, 0.0));

    float terminatorReact = !isStage ? saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.45 : 0.0;
    float reactive = saturate(max(drawData.ReactiveAndPolicy.x, terminatorReact));
    if (isEye) reactive = max(reactive, 0.65);

    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = shadingN;
    sOut.Roughness = (role == MDA_ROLE_METAL) ? 0.25 : 0.72;
    sOut.ReactiveMask = reactive;
    sOut.AoWeight = drawData.ReactiveAndPolicy.y;
    return sOut;
}
