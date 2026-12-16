// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "EndfieldV2Common.hlsli"

// Arknights: Endfield V2 Default Cel Surface (Three-Knot Diffuse, Clean High-Key Airy Shadow Floor, Grazing Edge Weight, Hair Micro-Striation)
// Plugin constants (80 bytes, backward-compatible with 64-byte fallback):
//   [0]  StyleParams0: shadowStrength, shadowValueLinear, shadowHue, warmStrength
//   [16] StyleParams1: saturation, contrast, brightness, transitionWidth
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

    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);
    float2 uvDx = ddx(sIn.Uv);
    float2 uvDy = ddy(sIn.Uv);
    float3 lightDir = EndfieldV2SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float animeFaceCelLit = EndfieldV2EvaluateFaceDimensionalLit(drawData, sIn.WorldPosition, lightDir);

    bool hasPluginCb = drawData.PluginBufferMeta.x != MDA_INVALID_RESOURCE && drawData.PluginBufferMeta.y >= 64u;
    bool hasTreatmentCb = drawData.PluginBufferMeta.x != MDA_INVALID_RESOURCE && drawData.PluginBufferMeta.y >= 80u;
    float4 p0 = MdaV2LoadPluginFloat4(drawData, 0u);
    float4 p1 = MdaV2LoadPluginFloat4(drawData, 16u);
    float4 p2 = MdaV2LoadPluginFloat4(drawData, 32u);
    float4 p3 = MdaV2LoadPluginFloat4(drawData, 48u);
    float4 p4 = hasTreatmentCb ? MdaV2LoadPluginFloat4(drawData, 64u) : float4(0.0, 1.0, 0.0, 0.12);

    float shadowStrength = hasPluginCb ? saturate(p0.x) : 1.0;
    float shadowValueLin = hasPluginCb ? clamp(p0.y, 0.04, 1.0) : 0.604;
    float shadowHue = hasPluginCb ? saturate(p0.z) : 0.50;
    float warmStrength = hasPluginCb ? saturate(p0.w) : 0.62;
    float saturation = hasPluginCb ? max(p1.x, 0.0) : 1.02;
    float contrast = hasPluginCb ? p1.y : 0.0;
    float brightness = hasPluginCb ? max(p1.z, 0.05) : 1.28;
    float transitionWidth = hasPluginCb ? max(p1.w, 1e-4) : 0.06;
    float packedRim = max(p3.w, 0.0);
    float rimStrengthBits = floor((packedRim + 0.5) / 4096.0);
    float rimEdgeBits = packedRim - rimStrengthBits * 4096.0;
    float rimEdge = hasPluginCb ? saturate(rimEdgeBits / 4095.0) : 0.48;
    float rimStrength = hasPluginCb ? saturate(rimStrengthBits / 4095.0) : 0.38;
    float3 shadowTint = (hasPluginCb && dot(p2.rgb, p2.rgb) > 1e-4) ? p2.rgb : float3(1.0, 0.91, 0.87);
    float threshold = (hasPluginCb && p2.w > 0.0) ? p2.w : 0.5;
    float3 warmColor = (hasPluginCb && dot(p3.rgb, p3.rgb) > 1e-4) ? p3.rgb : float3(1.0, 0.75, 0.51);
    float valueContrast = hasTreatmentCb ? p4.x : (isHair ? -0.05 : ((isFace || isEye || isStage) ? 0.0 : -0.08));
    float shadeGamma = hasTreatmentCb ? max(p4.y, 0.25) : (isHair ? 1.20 : ((isFace || isEye || isStage) ? 1.0 : 1.25));
    float hairHlStrength = hasTreatmentCb ? max(p4.z, 0.0) : (isHair ? 0.30 : 0.0);
    float hairHlWidth = hasTreatmentCb ? clamp(p4.w, 0.05, 0.50) : 0.12;

    float3 geoN = EndfieldV2SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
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
        albedo = EndfieldV2ApplyTreatmentAlbedo(albedo, valueContrast);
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
    float shadowVis = EndfieldV2EvalPrimaryShadow(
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
            float3 flDir = EndfieldV2SafeNormalize(drawData.StylizedFaceLightDir.xyz, -g_CameraForwardAndNear.xyz);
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
        // Endfield signature three-knot diffuse response shaped by Treatment ShadeGamma
        float baseLit = EndfieldV2LightResponse(rawNdotL, shadowVis, threshold, transitionWidth, 1.0, 1.0);
        litFactor = pow(saturate(baseLit), shadeGamma);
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
        // Endfield signature clean high-key airy shadow floor (~0.604 linear -> ~0.80 sRGB!)
        // Immediately brighter and cleaner than StarRail (~0.20) & WutheringWaves (~0.275),
        // with slightly crisper cloth/hair fold contrast (0.90x) so PCSM folds stay legible on white attire.
        float3 toonShadow = MdaV2SampleToonRamp(drawData, 0.0);
        float3 chromaBoost = EndfieldV2ShadowChromaBoost(albedo, isFace ? shadowHue * 0.40 : (isEye ? shadowHue * 0.35 : shadowHue));
        float envTintWeight = isFace ? 0.22 : 0.45;
        float3 envShadowChroma = lerp(float3(1.0, 1.0, 1.0),
            max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
            g_AmbientTintAndStrength.w * envTintWeight);
        float3 faceAwareShadowTint = isFace ? float3(0.98, 0.82, 0.80) : shadowTint;
        float effectiveShadowVal = isFace
            ? lerp(shadowValueLin, 0.68, 0.70)
            : ((isEye || isSkinOrFace) ? shadowValueLin : shadowValueLin * 0.90);
        float3 styledShadow = max(chromaBoost * faceAwareShadowTint * effectiveShadowVal * envShadowChroma, float3(0.08, 0.08, 0.08));
        float3 celShadow = lerp(toonShadow * envShadowChroma, styledShadow, saturate(shadowStrength));

        float3 litLight = max(lightColor * 1.05, ambientBase);
        float3 giToonRef = shadowStrength > 1e-4 ? min(toonShadow, celShadow) : toonShadow;
        directColor = albedo * EndfieldV2ComposeTwoZoneCel(lightColor, celShadow, ambientBase, litFactor);
        directColor = MdaV2ApplyCharacterRayGiAndAo(drawData, gi, albedo, directColor, litLight, giToonRef);

        // Warm peach-rose Hair-on-Face shadow tint on Face (attenuated in deep stage/cheek shadow so bangs never double-darken)
        float effectiveHairVis = lerp(1.0, hairOnFaceVis, smoothstep(0.18, 0.50, litFactor));
        if (isFace && effectiveHairVis < 0.999)
        {
            directColor = MdaV2ApplyWarmHairShadowTint(directColor, albedo, max(lightColor * 0.95, ambientBase), effectiveHairVis);
        }

        // Delicate Endfield warm golden three-knot terminator line (perceptual sRGB multiply)
        // On Face, bind the subsurface rim strictly to the two-zone cel boundary; Eyes stay spotless.
        float halfLambert = saturate(rawNdotL * 0.5 + 0.5);
        float sunShadowGate = smoothstep(0.22, 0.65, shadowVis);
        float ndotlTerm = (1.0 - smoothstep(0.0, 0.075, abs(halfLambert - threshold))) * sunShadowGate;
        float termBand = isEye
            ? 0.0
            : (isFace
                ? saturate(1.0 - abs(litFactor - 0.5) * 4.5) * 0.22 * sunShadowGate
                : ndotlTerm);
        if (termBand > 1e-4 && warmStrength > 1e-4)
        {
            float3 warmSrgb = LinearToSrgbExact(saturate(warmColor));
            float3 warmTintLin = SrgbToLinearExact(lerp(float3(1.0, 1.0, 1.0), warmSrgb, termBand * saturate(warmStrength) * (isHair ? 0.45 : 0.80)));
            directColor *= warmTintLin;
        }
        float effectiveHueShift = (isEye || isFace) ? 0.0 : (g_LightingFeedback.z * 0.35);
        directColor = MdaV2ApplyTerminatorAndShadowHue(
            directColor, albedo, litFactor, 0.0, effectiveHueShift, isSkinOrFace);
        nativePaletteBudget = MdaV2ComputeNativePaletteBudget(
            drawData, matFlags, albedo, litLight, directColor, giToonRef);

        // Endfield signature grazing edge thickness weight + rim highlight (non-face characters)
        if (!isFace && !isEye)
        {
            float ndotv = saturate(abs(dot(shadingN, sIn.ViewDir)));
            if (shadowStrength > 0.0)
            {
                float facing = 1.0 - pow(max(ndotv, 1e-4), 0.4);
                float thickWeight = facing * 0.62;
                float peakLin = max(directColor.r, max(directColor.g, directColor.b));
                float peakSrgb = LinearToSrgbExact(saturate(peakLin.xxx)).x;
                float weightFactor = lerp(1.0, max(peakSrgb * 0.45, 0.22), thickWeight);
                directColor *= weightFactor;
            }

            if (rimStrength > 1e-4)
            {
                float rimBand = smoothstep(saturate(1.0 - rimEdge), 1.0, 1.0 - ndotv);
                float rimGate = smoothstep(0.0, 0.25, shadowVis + 0.15);
                directColor += albedo * lightColor * (rimBand * saturate(rimStrength) * 0.35 * rimGate);
            }
        }

        // Endfield Hair-only UV-X micro-striation sheen (calibrated to V1 Default.hlsl frequency with fwidth AA)
        if (isHair && shadowStrength > 0.0)
        {
            float waveX = (sIn.Uv.x * 200.0 + 1e-6) * 0.999999;
            float hairWave = 0.5 + 0.5 * sin(20.0 * waveX - 1.57079633);
            float duvX = abs(uvDx.x) + abs(uvDy.x);
            float cyclesPerPixel = duvX * (200.0 * 0.999999 * 20.0 / 6.283185307);
            float aa = 1.0 - smoothstep(0.25, 0.75, cyclesPerPixel);
            float filteredWave = lerp(0.5, hairWave, aa);
            directColor *= lerp(1.0, 0.70, filteredWave);
        }
    }

    float3 specContrib = float3(0.0, 0.0, 0.0);
    float directPeak = max(directColor.r, max(directColor.g, directColor.b));
    float3 halfVec = EndfieldV2SafeNormalize(lightDir + sIn.ViewDir, shadingN);
    if (isHair)
    {
        float hairStrength = max(g_LightingFeedback.w, hairHlStrength);
        float3 rawHairSpec = MdaV2EvaluateHairAnisotropicSpecular(
            sIn.WorldPosition, shadingN, lightDir, sIn.ViewDir,
            albedo, drawData.SpecularAndPower.rgb, hairStrength, litFactor, clamp(hairHlWidth * 2.0, 0.16, 0.45),
            drawData.FaceCenterWorld.xyz, worldDx, worldDy, uvDx, uvDy);
        rawHairSpec *= lightColor;
        specContrib = MdaV2ApplyBoundedHairSpecular(directColor, rawHairSpec, shadowVis);
    }
    else if (!isFace && !isEye)
    {
        float specRaw = pow(saturate(dot(shadingN, halfVec)), max(drawData.SpecularAndPower.w, 1.0));
        if (!isStage && role != MDA_ROLE_METAL)
        {
            float satin = smoothstep(0.16, 0.56, specRaw) * 0.16;
            float core = smoothstep(0.40, 0.78, specRaw) * 0.36;
            specRaw = (satin + core) * ((role == MDA_ROLE_SKIN) ? 0.25 : 1.0);
        }
        float specHeadroom = (role == MDA_ROLE_METAL) ? 1.0 : lerp(0.28, 1.0, saturate(1.14 - directPeak));
        specContrib = drawData.SpecularAndPower.rgb * lightColor * (specRaw * litFactor * specHeadroom);
        specContrib += MdaV2EvaluateStylizedSphereAddSpecular(drawData, shadingN, sIn.ViewDir, halfVec, lightColor, litFactor, directPeak);
    }

    float3 multiLight = MdaV2EvaluateAdditionalNativeLights(
        drawData, sIn.WorldPosition, shadingN, nativeAlbedo, isFace || isEye, isStage, nativePaletteBudget);
    float3 litSum = isStage
        ? (directColor + specContrib + multiLight)
        : EndfieldV2ApplyLinearGrade(directColor + specContrib + multiLight, saturation, contrast, brightness, isFace);
    if (!sIn.IsFrontFace && !isStage && shadowStrength > 0.0)
        litSum *= 0.72;
    float3 finalHdr = SanitizeHdr(litSum + max(drawData.EmissionAndCutoff.rgb, 0.0));

    float terminatorReact = !isStage ? saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.42 : 0.0;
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
