// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"
#include "SurfaceContract.hlsli"
#include "MaterialCommon.hlsli"
#include "ShadowSampling.hlsli"
#include "LightingFeedback.hlsli"
#ifdef MDA_V2_OIT_GATHER
#include "TransparencyOitCommon.hlsli"
#endif

// Unified Modern V2 Geometry Base Pass (SM6.0+ Simulated Bindless):
// Single geometry pass outputs all 4 MRTs:
//   SV_Target0: R16G16B16A16_Float Linear HDR Color
//   SV_Target1: R16G16B16A16_Float World Normal (.xyz) + Roughness (.w)
//   SV_Target2: R16G16_Float       Screen-Space Velocity (pixels)
//   SV_Target3: R8G8B8A8_UNorm     Semantic Mask (Role, Flags, ReactiveMask, AoWeight)
//
// Also hosts:
// - Stencil Eye/Eyebrow-over-Hair secondary pass (PSEyeOverHair)
// - Translucent fragment gather (PSOitGather, DepthWriteMask.Zero)
// - Optional V2 Style Plugin Surface hook (#ifdef MDA_V2_HAS_PLUGIN_SURFACE)

cbuffer DrawCB : register(b2, space0)
{
    DrawConstantsData g_Draw;
};

struct VSIn
{
    float3 Position     : POSITION;
    float3 Normal       : NORMAL;
    float2 Uv           : TEXCOORD0;
    float3 PrevPosition : POSITION1;
#ifdef MDA_V2_HAS_VERTEX_EXTRAS
    float3 SmoothNormal  : NORMAL1;
    float  OutlineWeight : TEXCOORD1;
    float4 VertexColor   : COLOR0;
#endif
};

struct VSOut
{
    float4 Position      : SV_POSITION;
    float3 WorldPos      : TEXCOORD0;
    float3 WorldNormal   : TEXCOORD1;
    float3 SmoothNormal  : TEXCOORD2;
    // A partially covered MSAA pixel may have its centre outside the
    // primitive. Keep UV and opacity interpolation inside the atlas island.
    centroid float2 Uv           : TEXCOORD3;
    float4 CurrClip      : TEXCOORD4;
    float4 PrevClip      : TEXCOORD5;
    centroid float2 AdditionalUv : TEXCOORD6;
    float3 ModelPos      : TEXCOORD7;
    float3 ModelNormal   : TEXCOORD8;
    centroid float4 Uv1          : TEXCOORD9;
    centroid float4 Uv2          : TEXCOORD10;
    centroid float4 Uv3          : TEXCOORD11;
    centroid float4 Uv4          : TEXCOORD12;
    float3 RawRadialSeed : TEXCOORD13;
    centroid float4 VertexColor  : COLOR0;
};

struct BasePassMRT
{
    float4 ColorHdr     : SV_Target0;
    float4 WorldNormal  : SV_Target1;
    float2 Velocity     : SV_Target2;
    float4 SemanticMask : SV_Target3;
};

VSOut VSMainV2(VSIn input, uint vertexId : SV_VertexID)
{
    VSOut o;
    float4 worldPos = mul(float4(input.Position, 1.0), g_Draw.World);
    float4 prevWorldPos = mul(float4(input.PrevPosition, 1.0), g_Draw.PrevWorld);

    o.Position = mul(worldPos, g_ViewProjection);
    o.CurrClip = o.Position;
    o.PrevClip = mul(prevWorldPos, g_PrevViewProjection);
    o.WorldPos = worldPos.xyz;

    float3 worldN = mul(float4(input.Normal, 0.0), g_Draw.NormalWorld).xyz;
    o.WorldNormal = dot(worldN, worldN) > 1e-12 ? normalize(worldN) : float3(0.0, 1.0, 0.0);

#ifdef MDA_V2_HAS_VERTEX_EXTRAS
    float3 smoothN = mul(float4(input.SmoothNormal, 0.0), g_Draw.NormalWorld).xyz;
    o.SmoothNormal = dot(smoothN, smoothN) > 1e-12 ? normalize(smoothN) : o.WorldNormal;
    o.VertexColor = input.VertexColor;
#else
    o.SmoothNormal = o.WorldNormal;
    o.VertexColor = float4(1.0, 1.0, 1.0, 1.0);
#endif
    o.ModelPos = input.Position;
    o.ModelNormal = dot(input.Normal, input.Normal) > 1e-12 ? normalize(input.Normal) : float3(0.0, 1.0, 0.0);
    o.Uv = input.Uv;
    o.AdditionalUv = input.Uv;
    o.Uv1 = float4(input.Uv, 0.0, 1.0);
    o.Uv2 = float4(0.0, 0.0, 0.0, 1.0);
    o.Uv3 = float4(0.0, 0.0, 0.0, 1.0);
    o.Uv4 = float4(0.0, 0.0, 0.0, 1.0);
    if (g_Draw.LightReceiverMeta.w != MDA_INVALID_RESOURCE)
    {
        uint uvBase = vertexId * 64u;
        o.Uv1 = asfloat(g_RawBuf[NonUniformResourceIndex(g_Draw.LightReceiverMeta.w)].Load4(uvBase + 0u));
        o.Uv2 = asfloat(g_RawBuf[NonUniformResourceIndex(g_Draw.LightReceiverMeta.w)].Load4(uvBase + 16u));
        o.Uv3 = asfloat(g_RawBuf[NonUniformResourceIndex(g_Draw.LightReceiverMeta.w)].Load4(uvBase + 32u));
        o.Uv4 = asfloat(g_RawBuf[NonUniformResourceIndex(g_Draw.LightReceiverMeta.w)].Load4(uvBase + 48u));
        o.AdditionalUv = o.Uv1.xy;
    }
    o.RawRadialSeed = float3(0.0, 1.0, 0.0);
    if (g_Draw.PluginGeometryMeta.x != MDA_INVALID_RESOURCE)
        o.RawRadialSeed = asfloat(g_RawBuf[NonUniformResourceIndex(g_Draw.PluginGeometryMeta.x)].Load3(vertexId * 12u));
    return o;
}

// Directional lamps still light hair and rim. Only local lamps determine
// indoor fill and the transfer from the primary light to a room reflection.
float3 MdaV2IndoorFill(MdaV2NativeFeedback lights, float3 N, float3 albedo,
    uint surfaceClass, bool facial, float hairOnFaceVis, inout MdaV2ReflectionLight reflection)
{
    float energy = LuminanceRec709(lights.RoomIncident);
    float3 key = lights.RoomIncident / (1.0 + energy);
    float3 L = SafeNormalize(lights.RoomDirection, reflection.Direction);
    float coherence = length(lights.RoomDirection) / max(energy, 1e-4);
    float weight = smoothstep(0.05, 0.35, coherence) * saturate(LuminanceRec709(key) * 1.4);

    if (facial)
    {
        float3 faceKey = MdaV2ResolveCharacterPrimaryLight(key, true);
        float3 bounce = lerp(LuminanceRec709(lights.Bounce), lights.Bounce, 0.25);
        float bangVis = surfaceClass == MDA_SURFACE_CLASS_FACE ? lerp(0.86, 1.0, hairOnFaceVis) : 1.0;
        return albedo * (faceKey * (0.58 * weight) + bounce * 0.42) * bangVis;
    }

    float primary = LuminanceRec709(reflection.Color);
    float takeover = weight * smoothstep(primary, 1.0 + primary, LuminanceRec709(key));
    reflection.RoomWeight = takeover;
    reflection.Direction = SafeNormalize(lerp(reflection.Direction, L, takeover), L);
    reflection.Color = lerp(reflection.Color, key, takeover);

    bool hair = surfaceClass == MDA_SURFACE_CLASS_HAIR;
    bool skin = surfaceClass == MDA_SURFACE_CLASS_SKIN;
    float nl = dot(N, L);
    float plane = lerp(smoothstep(0.10, 0.28, nl), smoothstep(-0.08, 0.65, nl), hair ? 0.22 : 0.18);
    float3 keyFill = MdaV2ResolveCharacterPrimaryLight(key, false) * (weight * plane * (hair ? 0.96 : skin ? 0.92 : 1.05));
    float3 bounceTint = lerp(LuminanceRec709(lights.Bounce), lights.Bounce, 0.35);
    float3 shadowTint = skin ? float3(0.94, 0.82, 0.80) : float3(0.82, 0.83, 0.92);
    float3 ambFill = bounceTint * (skin ? 0.28 : hair ? 0.24 : 0.16) * lerp(shadowTint, 1.0, plane);
    return MdaV2ApplyTerminatorAndShadowHue(albedo * (keyFill + ambFill), albedo, plane,
        g_LightingFeedback.y * 0.55 * weight, g_LightingFeedback.z * 0.35, skin);
}

MdaV2SurfaceOutput EvaluateBuiltInModernV2Surface(MdaV2SurfaceInput sIn)
{
    MdaV2SurfaceOutput sOut = MdaV2CreateDefaultSurfaceOutput(sIn);
    uint role = sIn.SemanticRole;
    uint semFlags = sIn.SemanticFlags;
    uint matFlags = sIn.MaterialFlags;

    bool isStage = (role == MDA_ROLE_STAGE) || ((semFlags & MDA_SEM_IS_CHARACTER) == 0u);
    bool isCharacter = !isStage;
    bool isFace = (role == MDA_ROLE_FACE);
    bool isEye = (role == MDA_ROLE_EYE) || (role == MDA_ROLE_EYEBROW) || (role == MDA_ROLE_EYELASH);
    bool isHair = (role == MDA_ROLE_HAIR);
    uint surfaceClass = g_Draw.SurfacePbrMeta.x;
    bool isSkinOrFace = isFace || surfaceClass == MDA_SURFACE_CLASS_SKIN;

    // Evaluate screen-space derivatives and analytical 2D anime FaceSDF cel lighting in non-divergent flow BEFORE clip/discard and material branches.
    float3 worldDx = ddx(sIn.WorldPosition);
    float3 worldDy = ddy(sIn.WorldPosition);
    float2 uvDx = ddx(sIn.Uv);
    float2 uvDy = ddy(sIn.Uv);
    float3 lightDir = SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    bool common = (matFlags & MDA_MAT_GENERATED_COMMON_TOON) != 0u && MdaV2UsesAutomaticShading(g_Draw);
    float planeResponse = common ? saturate(g_Draw.FaceBasisForward.w) * g_PbrIblParams.w : 0.0;
    float animeFaceCelLit = MdaV2EvaluateAnimeFaceCel(g_Draw, sIn.WorldPosition, lightDir, 1.15, planeResponse);

    // 1. Sample linear albedo BEFORE sphere-map projection.
    float3 geoN = SafeNormalize(sIn.WorldNormal, float3(0.0, 1.0, 0.0));
    if (!sIn.IsFrontFace && g_Draw.ReactiveAndPolicy.w > 0.5 && dot(geoN, sIn.ViewDir) < 0.0)
        geoN = -geoN;

    float4 albedoSample = MdaV2SampleLinearAlbedo(g_Draw, sIn.Uv, sIn.VertexColor);
    // Sample once. A PMX multiply map masks the generated highlights as well as
    // the base color, even on black surfaces where the mask cannot be recovered from albedo.
    float3 sphereMul = 1.0;
    if ((matFlags & MDA_MAT_SPHERE_MULTIPLY) != 0u)
    {
        float sphereAlpha;
        sphereMul = MdaV2ApplySphereMap(g_Draw, sphereMul, geoN, sphereAlpha);
    }
    float3 albedo = albedoSample.rgb * sphereMul;
    float3 sphereMask = saturate(sphereMul);
    float3 nativeAlbedo = albedo;
    float subTexAlpha = 1.0;
    if ((matFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u)
    {
        albedo = MdaV2ApplySubTexture(g_Draw, albedo, sIn.AdditionalUv, subTexAlpha);
        if ((matFlags & MDA_MAT_SUB_TEXTURE_MULTIPLY) != 0u)
            nativeAlbedo = albedo;
    }
    float alpha = saturate(albedoSample.a * subTexAlpha);

    float lightStrength = max(g_PrimaryLightDirAndStrength.w, 0.0);
    float3 lightColor = max(g_PrimaryLightColorAndFloor.rgb, 0.0) * lightStrength;
    bool skin = common && surfaceClass == MDA_SURFACE_CLASS_SKIN && isCharacter;
    float3 charLightColor = MdaV2ResolveCharacterPrimaryLight(lightColor, isFace || isEye);
    if (skin)
        charLightColor = lerp(charLightColor, MdaV2ResolveCharacterPrimaryLight(lightColor, true), g_PbrIblParams.w);

    // 2. Shading normal (Sphere-Normal blend for ordinary PMX faces without FaceSDF)

    bool hasFaceSdf = isFace && ((matFlags & MDA_MAT_HAS_FACE_SDF_TEX) != 0u) && (g_Draw.TexIndices0.w != MDA_INVALID_RESOURCE);
    float3 shadingN = geoN;
    if (isFace && !hasFaceSdf && g_Draw.FaceBasisForward.w > 1e-4)
        shadingN = MdaV2BlendFaceSphereNormal(sIn.WorldPosition, geoN, g_Draw.FaceCenterWorld.xyz, g_Draw.FaceBasisForward.w);

    // 3. Four-Layer Mature Anime Shadow Evaluation (M3)
    float shadowVis = 1.0;
    float hairOnFaceVis = 1.0;
    float faceStageVis = 1.0;
    bool receiveSelfShadow = (matFlags & MDA_MAT_RECEIVE_SELF_SHADOW) != 0u;
    float2 screenPixel = sIn.ScreenUv * g_ViewportMetrics.xy;

    if (isFace || isEye)
    {
        // Screen-space bangs shadow applies ONLY to Face skin; Eyes/Eyebrows/Eyelashes stay completely free of hair shadow.
        hairOnFaceVis = isFace ? MdaV2SampleHairOnFaceShadow(sIn.WorldPosition, sIn.ScreenUv, g_Draw.FaceCenterWorld.w) : 1.0;
        // Stage building/roof CSM probe for Face/Eye (100% exempt from 3D PCSM).
        if (receiveSelfShadow)
            faceStageVis = MdaV2SampleFaceStageShadow(g_Draw, sIn.WorldPosition, lightDir, screenPixel, isEye);
        if (hasFaceSdf)
        {
            shadowVis = MdaV2EvaluateFaceSdfLighting(g_Draw, sIn.Uv, lightDir, hairOnFaceVis);
        }
        else
        {
            // Anime face and eye surfaces omit 3D shadow-map self-shadowing (PCSM/CSM) to eliminate nose/eyelid
            // polygon artifacts; face shading derives from 2D stylized head-basis cel + hair-on-face + stage probe.
            shadowVis = 1.0;
        }
    }
    else if (receiveSelfShadow)
    {
        float rawVis = isCharacter
            ? MdaV2SampleCharacterShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy)
            : MdaV2SampleStageShadow(sIn.WorldPosition, geoN, lightDir, screenPixel, worldDx, worldDy);
        shadowVis = (g_Draw.StylizedLightParams.z > 0.5)
            ? lerp(1.0, rawVis, saturate(g_Draw.StylizedLightParams.x))
            : rawVis;
    }

    // 4. Primary Cel / Stage Direct Lighting
    float rawNdotL = dot(shadingN, lightDir);
    float litFactor;
    if (hasFaceSdf)
    {
        litFactor = shadowVis * faceStageVis;
    }
    else if (isEye)
    {
        // Keep eyes/brows/lashes luminous across front and side light while responding gently to stage building shade.
        litFactor = smoothstep(0.10, 0.35, saturate(rawNdotL * 0.45 + 0.65)) * faceStageVis;
    }
    else if (isFace)
    {
        // Analytical 2D anime FaceSDF cel lighting (evaluated in non-divergent flow above),
        // smoothly grounded by faceStageVis.
        float celLit = animeFaceCelLit * faceStageVis;
        if (g_Draw.StylizedLightParams.z > 0.5 && g_Draw.StylizedFaceLightDir.w > 0.5)
        {
            float3 flDir = SafeNormalize(g_Draw.StylizedFaceLightDir.xyz, -g_CameraForwardAndNear.xyz);
            float headDirLit = saturate(dot(flDir, lightDir));
            litFactor = lerp(celLit, max(celLit, headDirLit * faceStageVis), saturate(g_Draw.StylizedLightParams.y) * 0.55);
        }
        else
        {
            litFactor = celLit;
        }
    }
    else if (isStage)
    {
        litFactor = saturate(rawNdotL) * shadowVis;
    }
    else if (g_Draw.OutlineParams.w > 0.5)
    {
        float halfLambert = rawNdotL * 0.5 + 0.5;
        float toonScalar = min(saturate(halfLambert), shadowVis);
        float lower = g_Draw.OutlineParams.y - g_Draw.OutlineParams.z * 0.5;
        float upper = g_Draw.OutlineParams.y + g_Draw.OutlineParams.z * 0.5;
        litFactor = g_Draw.OutlineParams.z <= 1e-5
            ? (toonScalar >= g_Draw.OutlineParams.y ? 1.0 : 0.0)
            : smoothstep(lower, upper, toonScalar);
    }
    else
    {
        // C1 smooth cel ramp prevents polygonal faceting on curved sleeves and clothing folds.
        float celNdotL = smoothstep(-0.04, 0.58, rawNdotL);
        litFactor = celNdotL * shadowVis;
    }

    MdaV2ClipGeometricCoverage(g_Draw, alpha, sIn.WorldNormal);
    alpha = MdaV2ApplySubTextureToonAlpha(g_Draw, alpha, matFlags, dot(geoN, lightDir), isFace ? faceStageVis : shadowVis);

    // 5. Low-Frequency Chromatic Scene Ambient & Controlled PMX Material.Ambient Convergence (M4)
    MdaV2GiContext gi = MdaV2BeginRayGiAmbient(g_Draw, shadingN, sIn.ScreenUv, isCharacter, isStage, matFlags);
    float3 lowFreqAmbient = gi.LowFreqAmbient;
    float3 ambientBase = gi.AmbientBase;

    float3 directColor;
    float3 nativePaletteBudget = float3(-1.0, -1.0, -1.0);
    bool facial = isFace || isEye || surfaceClass == MDA_SURFACE_CLASS_FACE || surfaceClass == MDA_SURFACE_CLASS_EYE;
    bool skyCharacter = MdaV2SkyCharacter(matFlags);
    float response = MdaV2SurfaceResponse(isCharacter, skyCharacter);
    bool neutral = response <= 0.0;
    bool directionC = isCharacter && !facial && !neutral;
    float nv = dot(shadingN, sIn.ViewDir);
    float rimWeight = directionC && (semFlags & MDA_SEM_ALLOW_RIM_LIGHT) != 0u
        ? saturate(g_Draw.RimColorAndWeight.w) * response : 0.0;
    float pigment = surfaceClass == MDA_SURFACE_CLASS_METAL ? MdaV2PigmentMask(albedo) : 0.0;
    float diffuseMetalScale = directionC ? MdaV2ComputeDiffuseMetalScale(surfaceClass, g_Draw.SurfacePbrParams0.x * response, pigment) : 1.0;
    if (isStage)
    {
        // Stage/Environment: bright sunlit direct light + hemisphere sky fill (~3:1 perceptual sun/shadow contrast,
        // NO anti-shadow additive ambient washout).
        bool isPhysicalStage = (matFlags & MDA_MAT_PHYSICAL_STAGE) != 0u;
        bool usePmxToon = (matFlags & MDA_MAT_USE_PMX_TOON_RAMP) != 0u;
        float stageNdotL = saturate(rawNdotL);
        float3 directRamp = (usePmxToon && !isPhysicalStage)
            ? (MdaV2SampleToonRamp(g_Draw, stageNdotL) * smoothstep(0.0, 0.15, stageNdotL))
            : float3(stageNdotL, stageNdotL, stageNdotL);
        float hemi = saturate(shadingN.y * 0.5 + 0.5);
        float3 sunDirect = lightColor * 1.55 * directRamp * shadowVis;
        float3 skyAmbient = ambientBase * lerp(0.65, 1.0, hemi);
        float3 giDirect = MdaV2ComputeStageRayGiBounce(gi, albedo, directRamp);
        directColor = albedo * (sunDirect + skyAmbient) + giDirect;
    }
    else
    {
        // Two-Zone Anime Cel Compositor (NO anti-shadow additive ambient fill!):
        // Lit zone keeps vivid anime palette; Shadow zone applies ToonRamp * chromatic ambient tint with
        // subtle ambient diffuse readability floor (scales down cleanly in dark rooms so DarkSceneAmbientFloor holds).
        bool hasPmxToon = (matFlags & MDA_MAT_USE_PMX_TOON_RAMP) != 0u;
        float3 toonFactor = (hasPmxToon || g_Draw.OutlineParams.w <= 0.5)
            ? MdaV2SampleToonRamp(g_Draw, litFactor)
            : lerp(g_Draw.ToonShadowColorAndSharp.rgb, float3(1.0, 1.0, 1.0), saturate(litFactor));
        float skinResponse = skin ? response : 0.0;
        float envTintWeight = isFace ? 0.22 : lerp(0.65, 0.22, skinResponse);
        float3 shadowEnvTint = lerp(float3(1.0, 1.0, 1.0),
            max(lowFreqAmbient / max(LuminanceRec709(lowFreqAmbient), 0.15), 0.25),
            g_AmbientTintAndStrength.w * envTintWeight);

        float litMask = saturate(litFactor);
        // Keep authored ramps, explicit cel thresholds and GI eligibility independent
        // from the built-in shaping of synthesized common presets.
        float3 paletteToon = toonFactor;
        if (skin || (common && isFace && !hasFaceSdf))
        {
            // A shared preset is an sRGB ramp. Its decoded grey endpoint is
            // too dark for skin next to a face lit by the analytic head plane.
            // Use the same cel palette, retaining the body's cast shadows.
            float formWeight = isFace ? saturate(g_Draw.FaceBasisForward.w) : 1.0;
            float wrap = saturate(rawNdotL * 0.5 + 0.5);
            float form = lerp(1.0, wrap, formWeight);
            float litValue = lerp(LuminanceRec709(MDA_V2_SKIN_SHADE), 1.0, form);
            float plane = isFace ? litMask : smoothstep(-0.18, 0.24, rawNdotL) * shadowVis;
            float3 high = MdaV2SampleToonRamp(g_Draw, 1.0);
            toonFactor = lerp(toonFactor, high * lerp(MDA_V2_SKIN_SHADE, litValue, plane), response);
            litMask = lerp(litMask, plane, response);
        }
        else if (directionC && (!hasPmxToon || common) && g_Draw.OutlineParams.w <= 0.5)
        {
            float nl = rawNdotL;
            if (common && isHair)
            {
                float3 radial = SafeNormalize(sIn.WorldPosition - g_Draw.FaceCenterWorld.xyz, shadingN);
                // Head-centred normals are appropriate on the crown. On a
                // hanging lock they point toward the floor, flattening an
                // entire side into the same unlit band.
                float3 up = SafeNormalize(cross(g_Draw.FaceBasisForward.xyz, g_Draw.FaceBasisRight.xyz), float3(0, 1, 0));
                float below = saturate(-dot(radial, up));
                float3 crown = MdaV2HairMacroNormal(shadingN, radial);
                nl = dot(SafeNormalize(lerp(crown, shadingN, below), shadingN), lightDir);
            }
            MdaV2ShapeCharacterToon(g_Draw, surfaceClass, nl, shadowVis, response, common, toonFactor, litMask);
        }

        float3 litLight = max(charLightColor * 1.05, ambientBase);
        float3 shadowBase = max(charLightColor * 0.92, ambientBase);
        float3 shadowLight = toonFactor * shadowEnvTint * shadowBase;
        // Preserve authored warm-pink PMX toon ramps (e.g. toon3.png) on faces instead of graying with cool sky ambient.
        float envReadabilityFloor = (isFace ? 0.05 : lerp(0.18, 0.05, skinResponse)) * saturate(LuminanceRec709(ambientBase));
        shadowLight = lerp(shadowLight, ambientBase, envReadabilityFloor);
        float3 baseCelLight = lerp(shadowLight, litLight * toonFactor, litMask);
        directColor = MdaV2ApplyCharacterRayGiAndAo(
            g_Draw, gi, albedo, albedo * baseCelLight, litLight, paletteToon);

        // Warm peach-skin Hair-on-Face shadow tint on ordinary PMX faces (preserves clean skin warmth under bangs).
        if (isFace && !hasFaceSdf && hairOnFaceVis < 0.999)
        {
            float effectiveHairVis = lerp(1.0, hairOnFaceVis, smoothstep(0.18, 0.50, litFactor));
            directColor = MdaV2ApplyWarmHairShadowTint(directColor, albedo, max(charLightColor * 0.95, ambientBase), effectiveHairVis);
        }

        // Warm Terminator Band + Cool/Warm Shadow Hue Shift (M4; strictly 0 hue shift on Face/Eye/Metal)
        float faceSunGate = smoothstep(0.22, 0.65, faceStageVis);
        float termGate = isStage ? 0.0 : (isFace ? faceSunGate : smoothstep(0.18, 0.65, shadowVis));
        float termStrength = (isEye || (directionC && surfaceClass == MDA_SURFACE_CLASS_METAL)) ? 0.0 : (isFace ? (g_LightingFeedback.y * 0.24 * termGate) : (g_LightingFeedback.y * 0.85 * termGate));
        float hueShiftScale = (isFace || isEye) ? 0.0 : (hasPmxToon ? 0.25 : 1.0);
        float hueShift = g_LightingFeedback.z * hueShiftScale * (1.0 - skinResponse);
        directColor = MdaV2ApplyTerminatorAndShadowHue(
            directColor, albedo, common ? litMask : litFactor,
            termStrength, hueShift, isSkinOrFace);
        directColor *= diffuseMetalScale;
        nativePaletteBudget = MdaV2ComputeNativePaletteBudget(
            g_Draw, matFlags, albedo * diffuseMetalScale, litLight, directColor, paletteToon);

        if (rimWeight > 0.0)
            directColor += MdaV2DirectionalRim(surfaceClass, albedo, charLightColor, lowFreqAmbient,
                rawNdotL, nv, shadowVis) * (rimWeight * (1.0 - pigment * 0.90));
    }

    // 6. Keep the direction and color of visible lamps independently of the diffuse palette budget.
    MdaV2PbrSurface surface = (MdaV2PbrSurface)0;
    if (!facial && !isHair)
    {
        surface = MdaV2PreparePbrSurface(g_Draw, albedo, shadingN, sIn.ViewDir, pigment);
        if (surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN)
        {
            surface.Anisotropy *= MdaV2UvAxis(shadingN, worldDx, worldDy, uvDx.yx, uvDy.yx, surface.T);
            surface.B = cross(shadingN, surface.T);
        }
    }
    if (neutral)
        surface.NativeScale = 0.0;
    MdaV2NativeFeedback lights;
    MdaV2NativeReceiver receiver = MdaV2NativeReceiverAt(sIn.WorldPosition);
    if (!facial && !neutral && (g_FrameFeatureFlags.x & MDA_FRAME_FLAG_HAS_PHYSICAL_STAGE) != 0u)
    {
        receiver.Dx = worldDx;
        receiver.Dy = worldDy;
    }
    float3 multiLightContrib = MdaV2EvaluateAdditionalNativeLights(g_Draw, receiver, shadingN,
        nativeAlbedo, facial, isStage, nativePaletteBudget, surface, isCharacter ? response : 0.0,
        lights);
    float3 localKey = lights.Incident / (1.0 + LuminanceRec709(lights.Incident));
    float3 localL = SafeNormalize(lights.Direction, lightDir);
    MdaV2ReflectionLight reflection;
    reflection.Direction = lightDir;
    reflection.Color = isStage ? lightColor : charLightColor;
    reflection.RoomWeight = 0.0;
    reflection.SkyCharacter = skyCharacter;
    if (isCharacter && any(lights.Bounce > 0.0))
    {
        float3 diffuse = albedo * diffuseMetalScale;
        float3 fill = MdaV2IndoorFill(lights, shadingN, diffuse, surfaceClass, facial, hairOnFaceVis, reflection);
        // The direct lobe has already spent part (possibly all) of the palette.
        float3 headroom = nativePaletteBudget.x >= 0.0
            ? nativePaletteBudget : diffuse * (facial ? 0.90 : 1.30) - directColor;
        multiLightContrib += MdaV2FitLightToBudget(fill * response, max(headroom - multiLightContrib, 0.0));
    }
    if (rimWeight > 0.0 && dot(lights.Direction, lights.Direction) > 1e-6)
        directColor += MdaV2DirectionalRim(surfaceClass, albedo, localKey, localKey,
            dot(shadingN, localL), nv, 1.0) * (rimWeight * 0.25 * (1.0 - pigment * 0.90));

    // 7. Face, eyes and brows retain their cel-only lighting.
    float3 specContrib = 0.0;
    if (!facial && (isHair || surfaceClass == MDA_SURFACE_CLASS_HAIR))
    {
        float3 strand = MdaV2ComputeHairStrandTangent(sIn.WorldPosition, shadingN,
            worldDx, worldDy, uvDx, uvDy, g_Draw.FaceCenterWorld.xyz);
        float3 hairSpec = MdaV2EvaluateHairKajiyaKayCore(strand, shadingN, lightDir, sIn.ViewDir,
            albedo, g_Draw.SpecularAndPower.rgb, g_LightingFeedback.w, litFactor, 0.24,
            g_Draw.FaceCenterWorld.xyz, sIn.WorldPosition) * charLightColor;
        if (response < 1.0)
            specContrib = MdaV2ApplyBoundedHairSpecular(directColor, hairSpec, shadowVis);
        if (!neutral)
        {
            // A single crown lobe follows the dominant incident direction. Only the
            // direct sun is occluded by the sun map; lamps have their own shadow atlas.
            float sunVis = smoothstep(0.16, 0.62, shadowVis);
            float3 sun = charLightColor * sunVis;
            float3 sky = MdaV2HasSpecularSky(skyCharacter) ? lowFreqAmbient * (0.65 * g_PbrIblParams.y) : 0.0;
            float3 keyDir = SafeNormalize(lightDir * LuminanceRec709(sun) + localL * LuminanceRec709(localKey)
                + float3(0.0, LuminanceRec709(sky), 0.0), lightDir);
            float hairShade;
            float3 ring = MdaV2EvaluateDirectionCHairAngelRing(g_Draw, sIn.WorldPosition, strand,
                shadingN, keyDir, sIn.ViewDir, albedo, sun + localKey + sky, hairShade);
            directColor *= lerp(1.0, hairShade, response);
            float3 strandReflection = MdaV2EvaluateHairStrandIbl(g_Draw, strand, shadingN, sIn.ViewDir,
                reflection, litFactor);
            if (common)
                strandReflection += MdaV2HairFiberReflection(g_Draw, shadingN, strand, sIn.ViewDir, keyDir,
                    albedo, sun + localKey + sky);
            float3 crownSpec = MdaV2CompressStylizedSpecular(directColor, ring + hairSpec * (0.35 * sunVis) + strandReflection, 1.65);
            specContrib = lerp(specContrib, crownSpec * sphereMask, response);
        }
    }
    else if (!facial)
    {
        specContrib = MdaV2EvaluateSurfacePbr(
            g_Draw, surface, lights.Specular, shadingN, lightDir, directColor,
            isStage ? lightColor : charLightColor, reflection, litFactor,
            shadowVis, isCharacter, response, pigment, sphereMask);
    }
    if (isCharacter)
        specContrib *= smoothstep(0.0, 0.12, nv);

    // 8. Emission (linear HDR, drives HDR Bloom naturally!)
    float3 emission = max(g_Draw.EmissionAndCutoff.rgb, 0.0);

    float3 finalHdr = max(directColor + specContrib + multiLightContrib + emission, 0.0);

    // Explicit Reactive Mask for TAA / FSR / XeSS:
    // Flag sharp toon terminators, eyes, and translucent surfaces so temporal filters never ghost them.
    float terminatorReactivity = (isCharacter && !isStage) ? saturate(1.0 - abs(litFactor - 0.5) * 6.0) * 0.45 : 0.0;
    float reactive = saturate(max(g_Draw.ReactiveAndPolicy.x, terminatorReactivity));
    if (isEye) reactive = max(reactive, 0.65);

    sOut.ColorLinear = finalHdr;
    sOut.Alpha = alpha;
    sOut.ShadingNormal = shadingN;
    sOut.Roughness = g_Draw.SurfacePbrParams0.y;
    sOut.ReactiveMask = reactive;
    sOut.AoWeight = g_Draw.ReactiveAndPolicy.y;
    return sOut;
}

#ifdef MDA_V2_HAS_PLUGIN_SURFACE
#include "PluginV2Surface.hlsli"
#endif

BasePassMRT PSMainV2(VSOut input, bool isFrontFace : SV_IsFrontFace, uint primitiveId : SV_PrimitiveID)
{
    MdaV2SurfaceInput sIn;
    sIn.WorldPosition = input.WorldPos;
    sIn.WorldNormal = SafeNormalize(input.WorldNormal, float3(0.0, 1.0, 0.0));
    sIn.SmoothNormal = SafeNormalize(input.SmoothNormal, sIn.WorldNormal);
    sIn.ViewDir = ComputeViewDirection(input.WorldPos);
    sIn.Uv = input.Uv;
    sIn.AdditionalUv = input.AdditionalUv;
    sIn.ScreenUv = input.Position.xy * g_ViewportMetrics.zw;
    sIn.VertexColor = input.VertexColor;
    sIn.ClipW = input.CurrClip.w;
    sIn.IsFrontFace = isFrontFace;
    sIn.SemanticRole = g_Draw.MaterialMeta.x;
    sIn.SemanticFlags = g_Draw.MaterialMeta.y;
    sIn.MaterialFlags = g_Draw.MaterialMeta.z;
    sIn.ModelPosition = input.ModelPos;
    sIn.ModelNormal = SafeNormalize(input.ModelNormal, float3(0.0, 1.0, 0.0));
    sIn.Uv1 = input.Uv1;
    sIn.Uv2 = input.Uv2;
    sIn.Uv3 = input.Uv3;
    sIn.Uv4 = input.Uv4;
    sIn.RawRadialSeed = input.RawRadialSeed;
    uint resolvedPrimId = primitiveId;
    if (g_Draw.TranslucentRemapMeta.x != MDA_INVALID_RESOURCE)
    {
        ByteAddressBuffer primMap = g_RawBuf[NonUniformResourceIndex(g_Draw.TranslucentRemapMeta.x)];
        resolvedPrimId = primMap.Load((g_Draw.TranslucentRemapMeta.y + primitiveId) * 4u);
    }
    sIn.PrimitiveId = resolvedPrimId;

#ifdef MDA_V2_HAS_PLUGIN_SURFACE
    MdaV2SurfaceOutput sOut = MdaV2EvaluateSurface(sIn, g_Draw);
#else
    MdaV2SurfaceOutput sOut = EvaluateBuiltInModernV2Surface(sIn);
#endif

    BasePassMRT o;
    o.ColorHdr = float4(SanitizeHdr(sOut.ColorLinear), saturate(sOut.Alpha));
    o.WorldNormal = float4(SafeNormalize(sOut.ShadingNormal, sIn.WorldNormal), saturate(sOut.Roughness));
    o.Velocity = ComputeVelocityPixels(input.CurrClip, input.PrevClip);
    o.SemanticMask = EncodeSemanticMask(sOut.SemanticRole, sOut.SemanticFlags, sOut.ReactiveMask, sOut.AoWeight, g_Draw.MaterialMeta.z);
    return o;
}

#ifdef MDA_V2_OIT_GATHER
[earlydepthstencil]
float4 PSOitGather(VSOut input, bool isFrontFace : SV_IsFrontFace, uint primitiveId : SV_PrimitiveID
#ifdef MDA_V2_OIT_MSAA
    , uint sampleIndex : SV_SampleIndex
#endif
) : SV_Target3
{
    BasePassMRT surface = PSMainV2(input, isFrontFace, primitiveId);
    uint2 tilePixel = uint2(input.Position.xy) - g_RootU0.xy;

#ifdef MDA_V2_OIT_MSAA
    // Keep material interpolation as in the base pass, but sort at the sample's actual depth.
    // Modern V2 uses a [0, 1] viewport depth range.
    float2 clipZW = EvaluateAttributeAtSample(input.CurrClip.zw, sampleIndex);
    float depth = saturate(clipZW.x / clipZW.y);
#else
    uint sampleIndex = 0u;
    float depth = input.Position.z;
#endif

    // PSMainV2 owns the coverage decision. Do not cut additional fragments by blend alpha.
    if (all(tilePixel < g_RootU0.zw) && sampleIndex < g_RootU1.x)
        MdaV2OitAppend(tilePixel, sampleIndex, depth, g_RootU1.z + primitiveId, surface.ColorHdr);

    return surface.SemanticMask;
}
#endif

// M4 Stencil Eye / Eyebrow-over-Hair secondary pass:
// Executed with DepthFunc = Less (Reverse-Z) + StencilFunc = Equal(HairMaskBit | charGroupId << 3) + AlphaBlend.
// Only affects Eye/Eyebrow/Eyelash pixels occluded behind Hair bangs!
BasePassMRT PSEyeOverHair(VSOut input, bool isFrontFace : SV_IsFrontFace, uint primitiveId : SV_PrimitiveID)
{
    BasePassMRT o = PSMainV2(input, isFrontFace, primitiveId);
    float opacity = saturate(g_LightingFeedback2.w);
    o.ColorHdr.a = saturate(o.ColorHdr.a * opacity);
    clip(o.ColorHdr.a - 0.01);
    if (g_FrameFeatureFlags.z != 0u && g_AuxResourceIndices.x != MDA_INVALID_RESOURCE)
    {
        float2 screenUv = input.Position.xy * g_ViewportMetrics.zw;
        float hairDeviceDepth = SampleBindlessDepthLevel(g_AuxResourceIndices.x, MDA_SAMPLER_POINT_CLAMP, screenUv, 0.0);
        if (hairDeviceDepth <= 0.0 || input.Position.z >= hairDeviceDepth)
            clip(-1.0);
        float eyeViewZ = LinearizeDepthFromWorldPos(input.WorldPos);
        float hairViewZ = LinearizeDepthFromWorldPos(ReconstructWorldPosition(screenUv, hairDeviceDepth));
        if (abs(eyeViewZ - hairViewZ) > 2.5)
            clip(-1.0);
    }
    // Eye overlays follow opaque contact shadows. Shield them from SSAO and flag high reactivity over hair.
    o.SemanticMask = EncodeSemanticMask(
        g_Draw.MaterialMeta.x,
        (g_Draw.MaterialMeta.y & ~MDA_SEM_ALLOW_CONTACT_SHAD) | MDA_SEM_SHIELD_SSAO | MDA_SEM_IS_FACE_OR_EYE,
        max(o.SemanticMask.b, 0.75),
        0.0, g_Draw.MaterialMeta.z);
    return o;
}
