// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#ifndef MDA_MODERN_V2_SURFACE_PBR_HLSLI
#define MDA_MODERN_V2_SURFACE_PBR_HLSLI

#include "Common.hlsli"
#include "MaterialCommon.hlsli"

// Direction C — Stylized Pseudo-PBR Anime Surface Shading Helpers:
// - Semantic surface class IDs (0..11) matching Yukiori.Core.MaterialSurfaceClass.
// - Karis/Lazarov EnvBRDFApprox + prefiltered GGX sky cubemap IBL (with studio fallback & strict guardrails).
// - GGX, Anisotropic GGX (SilkSatin / Hair strand IBL), Charlie Sheen (Cloth / Silk / Lace),
//   ClearCoat (Leather / GemGlass), Lace backlit translucency, and Native Scene-Light PBR specular.
// - Face & Eye HARD LINE: zero SpecularIbl, zero ClearCoat, zero Anisotropy, DiffuseMetalScale=1.0, SphereAddResidualScale=1.0.

static const uint MDA_SURFACE_CLASS_DEFAULT    = 0u;
static const uint MDA_SURFACE_CLASS_FACE       = 1u;
static const uint MDA_SURFACE_CLASS_EYE        = 2u;
static const uint MDA_SURFACE_CLASS_HAIR       = 3u;
static const uint MDA_SURFACE_CLASS_SKIN       = 4u;
static const uint MDA_SURFACE_CLASS_CLOTH      = 5u;
static const uint MDA_SURFACE_CLASS_LEATHER    = 6u;
static const uint MDA_SURFACE_CLASS_SILK_SATIN = 7u;
static const uint MDA_SURFACE_CLASS_LACE_SHEER = 8u;
static const uint MDA_SURFACE_CLASS_METAL      = 9u;
static const uint MDA_SURFACE_CLASS_GEM_GLASS  = 10u;
static const uint MDA_SURFACE_CLASS_STAGE      = 11u;

static const float3 MDA_V2_SKIN_SHADE = float3(0.84, 0.67, 0.64);
static const float MDA_LEATHER_COAT_ROUGHNESS  = 0.16;

bool MdaV2UsesAutomaticShading(DrawConstantsData mat)
{
    uint flags = mat.MaterialMeta.z;
    return mat.OutlineParams.w <= 0.5 && mat.StylizedLightParams.z <= 0.5
        && ((flags & MDA_MAT_USE_PMX_TOON_RAMP) == 0u || (flags & MDA_MAT_GENERATED_COMMON_TOON) != 0u);
}

bool MdaV2HasSpecularSky(bool isCharacter)
{
    return MdaV2ReceivesSky(isCharacter) && g_PbrIblParams.z > 0.5 && g_PbrResourceIndices.x != MDA_INVALID_RESOURCE;
}

// A character's surface blend is independent of sky availability and IBL gain.
// A physical stage can use its sky even when character feedback is off.
float MdaV2SurfaceResponse(bool isCharacter, bool skyCharacter)
{
    return !isCharacter && MdaV2HasSpecularSky(skyCharacter) ? 1.0 : g_PbrIblParams.w;
}

// A metal draw can share one atlas with enamel and gemstones. Preserve their
// local hue in the diffuse lobe and filter broad reflections by pigment.
float MdaV2PigmentMask(float3 albedo)
{
    float peak = max(albedo.r, max(albedo.g, albedo.b));
    float chroma = peak - min(albedo.r, min(albedo.g, albedo.b));
    return smoothstep(0.38, 0.87, chroma / max(peak, 0.015));
}

float MdaV2ComputeDiffuseMetalScale(uint surfaceClass, float metallic, float pigment)
{
    if (surfaceClass == MDA_SURFACE_CLASS_METAL)
        return lerp(1.0, lerp(0.42, 0.98, pigment), saturate(metallic));
    return 1.0;
}

// Crisp 2-zone anime cel with gentle fold rounding; preserves authored dark ramps and exact lit endpoint.
void MdaV2ShapeCharacterToon(DrawConstantsData mat, uint surfaceClass, float nl, float visibility, float response, bool generatedCommon,
    inout float3 toon, inout float lit)
{
    bool hair = surfaceClass == MDA_SURFACE_CLASS_HAIR;
    bool skin = surfaceClass == MDA_SURFACE_CLASS_SKIN;
    bool sheer = surfaceClass == MDA_SURFACE_CLASS_LACE_SHEER;
    bool hard = surfaceClass == MDA_SURFACE_CLASS_METAL || surfaceClass == MDA_SURFACE_CLASS_LEATHER;
    float cel = smoothstep(0.02, 0.24, nl);
    float form = smoothstep(-0.18, 0.68, nl);
    float shaped = lerp(cel, form, hair ? 0.26 : 0.20) * visibility;
    float3 shade = skin ? MDA_V2_SKIN_SHADE
        : hair ? float3(0.64, 0.59, 0.72)
        : sheer ? float3(0.66, 0.64, 0.76)
        : hard ? float3(0.38, 0.38, 0.48) : float3(0.54, 0.54, 0.64);
    float materialWeight = skin ? 0.36 : hard ? 0.78 : hair ? 0.62 : 0.64;
    if (generatedCommon)
    {
        // The shared PMX preset supplies tinted endpoints. Reconstruct the transition
        // once from the material planes so a quantized step cannot split a lock.
        float3 low = MdaV2SampleToonRamp(mat, 0.0);
        float3 high = MdaV2SampleToonRamp(mat, 1.0);
        // An unclassified Body may contain exposed shoulders as well as clothes.
        // Keep its preset hue instead of imposing the violet textile shadow.
        float3 shadow = surfaceClass == MDA_SURFACE_CLASS_DEFAULT
            ? low : lerp(low, shade * high, materialWeight);
        // A fully quantized lit band loses the orientation of folds and locks.
        // Wrap the diffuse cosine inside the lit region, leaving the terminator
        // and the normal-facing endpoint fixed.
        float wrapped = saturate(nl * 0.5 + 0.5);
        // Keep variation within the shadow on hair as well. Do not
        // let the back of a lock fall below the two-endpoint product.
        if (hair)
            shadow *= lerp(shadow, 1.0, wrapped);
        toon = lerp(toon, lerp(shadow, high, shaped * wrapped), response);
        lit = lerp(lit, shaped, response);
        return;
    }
    // Fade out before the original lit endpoint, even for a partially visible key.
    float weight = response * (1.0 - lit) * materialWeight;
    toon = lerp(toon, min(toon, lerp(shade, 1.0, shaped)), weight);
    lit = lerp(lit, shaped, weight);
}

float3 MdaV2DirectionalRim(uint surfaceClass, float3 albedo, float3 lightColor,
    float3 ambient, float nl, float nv, float visibility)
{
    float edge = smoothstep(0.0, 0.10, nv) * (1.0 - smoothstep(0.06, 0.32, nv));
    float sun = smoothstep(-0.22, 0.45, nl) * smoothstep(0.05, 0.60, visibility);
    float albedoLuma = LuminanceRec709(saturate(albedo));
    float darkAtten = lerp(0.24, 1.0, smoothstep(0.02, 0.25, albedoLuma));
    float weight = surfaceClass == MDA_SURFACE_CLASS_SKIN ? 0.18
        : surfaceClass == MDA_SURFACE_CLASS_HAIR ? 1.15
        : surfaceClass == MDA_SURFACE_CLASS_LACE_SHEER ? 0.95
        : surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN ? 0.70
        : surfaceClass == MDA_SURFACE_CLASS_LEATHER ? 0.55
        : surfaceClass == MDA_SURFACE_CLASS_METAL ? 0.45
        : 0.42;
    float3 tint = lerp(lightColor, min(ambient * 1.4, lightColor * 1.4), 0.22);
    float3 surfaceTint = lerp(float3(0.85, 0.88, 0.96), saturate(albedo) * 0.60 + 0.40, 0.55);
    return tint * surfaceTint * (edge * sun * weight * darkAtten * g_LightingFeedback2.x);
}

float MdaV2ComputeSphereAddResidualScale(DrawConstantsData mat, uint surfaceClass, bool isCharacter)
{
    if (surfaceClass == MDA_SURFACE_CLASS_FACE || surfaceClass == MDA_SURFACE_CLASS_EYE)
        return 1.0;
    if (mat.SurfacePbrParams0.z <= 1e-4)
        return 1.0;
    float iblStrength = isCharacter ? saturate(g_PbrIblParams.y) : 1.0;
    return saturate(1.0 - saturate(mat.SurfacePbrParams1.w) * iblStrength);
}

// Karis / Lazarov analytical split-sum BRDF approximation.
float3 MdaV2EnvBrdfApprox(float3 specularColor, float roughness, float ndotv)
{
    const float4 c0 = float4(-1.0, -0.0275, -0.572, 0.022);
    const float4 c1 = float4(1.0, 0.0425, 1.04, -0.04);
    float4 r = saturate(roughness) * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * saturate(ndotv))) * r.x + r.y;
    float2 ab = float2(-1.04, 1.04) * a004 + r.zw;
    return specularColor * ab.x + saturate(50.0 * specularColor.g) * ab.y;
}

float3 MdaV2FresnelSchlick(float cosTheta, float3 f0)
{
    float p = pow(saturate(1.0 - cosTheta), 5.0);
    return f0 + (1.0 - f0) * p;
}

float MdaV2DistributionGgx(float ndoth, float roughness)
{
    float a = max(roughness * roughness, 0.002);
    float a2 = a * a;
    // N.H is saturated and alpha has a positive floor. Keep the peak at 1/(pi*alpha^2)
    // even for polished surfaces, where clamping the squared denominator reverses it.
    float nh2 = ndoth * ndoth;
    float ratio = a / ((1.0 - nh2) + a2 * nh2);
    return ratio * ratio / MDA_PI;
}

float MdaV2VisibilitySmithGgx(float ndotl, float ndotv, float roughness)
{
    float a = max(roughness * roughness, 0.002);
    float a2 = a * a;
    float ggxV = ndotl * sqrt(max(ndotv * ndotv * (1.0 - a2) + a2, 1e-6));
    float ggxL = ndotv * sqrt(max(ndotl * ndotl * (1.0 - a2) + a2, 1e-6));
    return 0.5 / max(ggxV + ggxL, 1e-5);
}

float MdaV2DistributionGgxAniso(float ndoth, float tdoth, float bdoth, float at, float ab)
{
    // Stretch the unit half-vector in tangent space before squaring. The caller bounds
    // both axes away from zero, so this is also stable on a narrow specular lobe.
    float3 v = float3(tdoth / at, bdoth / ab, ndoth);
    float v2 = dot(v, v);
    return rcp(MDA_PI * at * ab * v2 * v2);
}

float MdaV2DistributionCharlie(float roughness, float ndoth)
{
    float r = clamp(roughness, 0.05, 1.0);
    float invR = 1.0 / r;
    float cos2h = ndoth * ndoth;
    float sin2h = max(1.0 - cos2h, 0.0078125);
    return (2.0 + invR) * pow(sin2h, invR * 0.5) / (2.0 * MDA_PI);
}

float MdaV2EvaluateCharlieSheen(float3 N, float3 V, float3 L, float roughness, float sheenWeight)
{
    if (sheenWeight <= 1e-4)
        return 0.0;
    float3 H = SafeNormalize(L + V, N);
    float ndoth = saturate(dot(N, H));
    float ndotv = max(dot(N, V), 1e-4);
    float ndotl = max(dot(N, L), 1e-4);
    float d = MdaV2DistributionCharlie(roughness, ndoth);
    float vis = 1.0 / max(4.0 * (ndotl + ndotv - ndotl * ndotv), 1e-4);
    return min(d * vis * sheenWeight, 2.5);
}

float3 MdaV2ComputeAnisoBentNormal(float3 N, float3 V, float3 T, float anisotropy)
{
    if (abs(anisotropy) <= 1e-4)
        return N;
    float3 anisoDir = anisotropy >= 0.0 ? cross(N, T) : T;
    float3 bendDir = SafeNormalize(cross(anisoDir, V), N);
    float3 bentN = SafeNormalize(cross(bendDir, anisoDir), N);
    return SafeNormalize(lerp(N, bentN, saturate(abs(anisotropy) * 0.55)), N);
}

// The direct light and the dominant reflection can come from different
// sources, for example when the sun is occluded by a roof.
struct MdaV2ReflectionLight
{
    float3 Direction;
    float3 Color;
    float RoomWeight;
    bool SkyCharacter;
};

// Samples GGX prefiltered sky cubemap when sky is active AND allowed for this surface,
// or falls back to a clean studio reflection lobe (or 0 in neutral-palette mode).
// Stage-only environments leave character reflections on the no-sky palette.
float3 MdaV2SampleSpecularIbl(float3 reflectDir, float roughness, bool isCharacter, MdaV2ReflectionLight source)
{
    if (MdaV2HasSpecularSky(source.SkyCharacter))
    {
        float mip = clamp(roughness, 0.0, 1.0) * max(g_PbrIblParams.x, 0.0);
        float3 prefiltered = MdaV2SampleSkyRadiance(g_PbrResourceIndices.x, reflectDir, mip);
        if (isCharacter)
        {
            float maxBright = max(g_AmbientClampParams.x, 0.25) * 1.45;
            float maxSat = min(saturate(g_AmbientClampParams.y) * 1.15, 0.95);
            prefiltered = ClampSaturationAndBrightness(prefiltered, maxBright, maxSat);
        }
        return SanitizeHdr(prefiltered);
    }

    float3 upper = MdaV2AmbientTint(source.SkyCharacter);
    float3 lower = MdaV2GroundTint(source.SkyCharacter);
    float intensity = source.SkyCharacter ? g_CharacterAmbient.w : g_SkyGroundAndIntensity.w;
    float3 studioUpper = max(intensity > 1e-4 ? upper : 0.0, float3(0.32, 0.36, 0.44)) * 1.45;
    float3 studioLower = max(intensity > 1e-4 ? lower : 0.0, float3(0.16, 0.16, 0.19)) * 1.15;
    float hemi = saturate(reflectDir.y * 0.5 + 0.5);
    float3 studioBase = lerp(studioLower, studioUpper, hemi);

    float keyAlign = saturate(dot(reflectDir, source.Direction));
    float glossExp = lerp(48.0, 3.0, saturate(roughness));
    float keyLobe = pow(keyAlign, glossExp) * lerp(1.6, 0.25, saturate(roughness));
    float studioStrength = saturate(max(LuminanceRec709(source.Color) * 1.8, intensity)) * lerp(1.0, 0.35, source.RoomWeight);
    return max(studioBase * studioStrength + source.Color * keyLobe, 0.0);
}

float3 MdaV2CompressStylizedSpecular(float3 directColor, float3 rawSpec, float ceiling)
{
    float3 safeSpec = SanitizeHdr(max(rawSpec, 0.0));
    float specPeak = max(safeSpec.r, max(safeSpec.g, safeSpec.b));
    if (specPeak <= 1e-5)
        return float3(0.0, 0.0, 0.0);

    float directPeak = max(directColor.r, max(directColor.g, directColor.b));
    float budget = max(ceiling - directPeak * 0.55, 0.35);
    float headroom = lerp(0.65, 1.0, saturate((ceiling - directPeak) / max(ceiling, 1.0)));
    float3 weighted = safeSpec * headroom;
    float wPeak = specPeak * headroom;
    float compressedPeak = (budget * wPeak) / max(wPeak + budget, 1e-5);
    return weighted * (compressedPeak / max(wPeak, 1e-5));
}

float3 MdaV2EvaluateDirectBrdf(
    uint surfaceClass,
    float3 N,
    float3 V,
    float3 L,
    float3 T,
    float3 B,
    float3 f0,
    float roughness,
    float anisotropy,
    float sheen,
    float clearCoat,
    float translucency,
    float3 baseAlbedo,
    float3 specTint,
    float3 lightColor,
    float ndotl)
{
    float rawNdotV = dot(N, V);
    float ndotv = max(rawNdotV, 1e-4);
    float3 directSpec = float3(0.0, 0.0, 0.0);
    if (rawNdotV > 1e-4)
    {
        float3 H = SafeNormalize(L + V, N);
        float ndoth = saturate(dot(N, H));
        float vdoth = saturate(dot(V, H));
        float3 F = MdaV2FresnelSchlick(vdoth, f0);

        float D;
        if (abs(anisotropy) > 1e-4 && (surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN || surfaceClass == MDA_SURFACE_CLASS_HAIR))
        {
            float aniso = clamp(anisotropy, -0.9, 0.9);
            float a = max(roughness * roughness, 0.004);
            float at = max(a * (1.0 + aniso), 0.002);
            float ab = max(a * (1.0 - aniso), 0.002);
            D = MdaV2DistributionGgxAniso(ndoth, dot(T, H), dot(B, H), at, ab);
        }
        else
        {
            D = MdaV2DistributionGgx(ndoth, roughness);
        }

        float Vis = MdaV2VisibilitySmithGgx(max(ndotl, 1e-4), ndotv, roughness);
        directSpec = F * (D * Vis * ndotl) * specTint;

        if (clearCoat > 1e-4)
        {
            float coatRoughness = (surfaceClass == MDA_SURFACE_CLASS_LEATHER) ? MDA_LEATHER_COAT_ROUGHNESS : 0.12;
            float coatF0Val = (surfaceClass == MDA_SURFACE_CLASS_LEATHER) ? 0.09 : 0.04;
            float coatD = MdaV2DistributionGgx(ndoth, coatRoughness);
            float coatVis = MdaV2VisibilitySmithGgx(max(ndotl, 1e-4), ndotv, coatRoughness);
            float coatF = MdaV2FresnelSchlick(vdoth, float3(coatF0Val, coatF0Val, coatF0Val)).r;
            float coatBoost = (surfaceClass == MDA_SURFACE_CLASS_LEATHER) ? 2.40 : 1.35;
            directSpec += float3(1.0, 1.0, 1.0) * (coatD * coatVis * coatF * clearCoat * coatBoost * ndotl);
        }

        if (sheen > 1e-4)
        {
            float effSheen = (surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN) ? sheen * 1.10 : sheen;
            float sheenTerm = MdaV2EvaluateCharlieSheen(N, V, L, max(roughness, 0.35), effSheen);
            float3 sheenColor = lerp(float3(1.0, 1.0, 1.0), baseAlbedo, 0.72);
            float grazingBoost = lerp(0.25, 0.95, pow(1.0 - ndotv, 3.0));
            directSpec += sheenColor * (sheenTerm * ndotl * grazingBoost);
        }
    }

    float3 result = directSpec * lightColor;

    if (surfaceClass == MDA_SURFACE_CLASS_LACE_SHEER)
    {
        if (translucency > 1e-4)
        {
            float backScatter = pow(saturate(dot(V, -(L + N * 0.35))), 2.5) * 0.65
                + saturate(dot(-N, L) * 0.5 + 0.5) * 0.35;
            result += baseAlbedo * lightColor * (backScatter * translucency * 1.15);
        }
        float sheerRim = pow(1.0 - ndotv, 2.0) * 0.55 * smoothstep(0.0, 0.12, rawNdotV);
        result += lerp(float3(1.0, 1.0, 1.0), baseAlbedo, 0.40) * lightColor * sheerRim;
    }

    return max(result, 0.0);
}

// The primary light and native lamps use one material evaluation per pixel.
struct MdaV2PbrSurface
{
    uint ClassId;
    float3 Albedo;
    float3 View;
    float3 T;
    float3 B;
    float3 F0;
    float3 SpecTint;
    float Roughness;
    float Anisotropy;
    float Sheen;
    float ClearCoat;
    float NativeScale;
};

MdaV2PbrSurface MdaV2PreparePbrSurface(DrawConstantsData mat, float3 baseAlbedo, float3 N, float3 V, float pigment)
{
    uint surfaceClass = mat.SurfacePbrMeta.x;
    float metallic = saturate(mat.SurfacePbrParams0.x);
    // Per-class F0 & specular tint
    float dielectricF0 = (surfaceClass == MDA_SURFACE_CLASS_SKIN) ? 0.024
        : (surfaceClass == MDA_SURFACE_CLASS_GEM_GLASS) ? 0.08
        : 0.04;
    float3 f0;
    if (surfaceClass == MDA_SURFACE_CLASS_METAL)
    {
        f0 = lerp(float3(0.05, 0.05, 0.05), lerp(max(baseAlbedo * 1.15, 0.16), baseAlbedo, pigment), metallic);
    }
    else if (surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN)
    {
        f0 = lerp(float3(0.07, 0.07, 0.07), saturate(baseAlbedo * 0.35 + 0.07), 0.6);
    }
    else
    {
        f0 = lerp(float3(dielectricF0, dielectricF0, dielectricF0), baseAlbedo, metallic);
    }

    float specColorLuma = LuminanceRec709(max(mat.SpecularAndPower.rgb, 0.0));
    float3 authoredTint = specColorLuma > 1e-4
        ? lerp(float3(1.0, 1.0, 1.0), max(mat.SpecularAndPower.rgb, 0.0) / max(specColorLuma, 0.25), 0.55)
        : float3(1.0, 1.0, 1.0);
    float3 specTint = (surfaceClass == MDA_SURFACE_CLASS_METAL)
        ? lerp(float3(1.0, 1.0, 1.0), authoredTint, 0.35)
        : authoredTint;

    MdaV2PbrSurface surface;
    surface.ClassId = surfaceClass;
    surface.Albedo = baseAlbedo;
    surface.View = V;
    surface.T = surface.B = 0.0;
    surface.F0 = f0;
    surface.SpecTint = specTint;
    surface.Roughness = clamp(mat.SurfacePbrParams0.y, 0.04, 1.0);
    surface.Anisotropy = clamp(mat.SurfacePbrParams0.w, -0.95, 0.95);
    surface.Sheen = max(mat.SurfacePbrParams1.x, 0.0);
    surface.ClearCoat = saturate(mat.SurfacePbrParams1.y);
    surface.NativeScale = surfaceClass == MDA_SURFACE_CLASS_METAL ? 1.35
        : surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN ? 0.48
        : surfaceClass == MDA_SURFACE_CLASS_LEATHER ? 0.42
        : surfaceClass == MDA_SURFACE_CLASS_GEM_GLASS ? 0.70
        : (surfaceClass == MDA_SURFACE_CLASS_CLOTH || surfaceClass == MDA_SURFACE_CLASS_DEFAULT) ? 0.14 : 0.0;
    return surface;
}

static const float MDA_NATIVE_SPECULAR_LIMIT = 4.0;

// Called with the same attenuation and shadow visibility as the diffuse lobe.
float3 MdaV2EvaluateNativeLightPbrSpecular(MdaV2PbrSurface surface, float3 N, float3 L,
    float3 lightColor, float intensity)
{
    float ndotl = saturate(dot(N, L));
    if (surface.NativeScale <= 0.0 || ndotl <= 1e-5 || dot(N, surface.View) <= 1e-4)
        return 0.0;

    bool leather = surface.ClassId == MDA_SURFACE_CLASS_LEATHER;
    float3 lampSpec = MdaV2EvaluateDirectBrdf(
        surface.ClassId, N, surface.View, L, surface.T, surface.B, surface.F0,
        surface.Roughness, surface.Anisotropy,
        surface.Sheen, leather ? surface.ClearCoat * 0.45 : surface.ClearCoat, 0.0,
        surface.Albedo, surface.SpecTint, lightColor * min(intensity * surface.NativeScale, MDA_NATIVE_SPECULAR_LIMIT), ndotl);
    if (surface.ClassId != MDA_SURFACE_CLASS_METAL && surface.ClassId != MDA_SURFACE_CLASS_GEM_GLASS)
    {
        float3 H = SafeNormalize(L + surface.View, N);
        float nh = saturate(dot(N, H));
        lampSpec *= smoothstep(0.55, 0.90, nh);

        // A textile key produces a broad dyed sheen band on folds facing the
        // half vector. Keep it view dependent and separate from diffuse fill.
        if (surface.ClassId == MDA_SURFACE_CLASS_CLOTH || surface.ClassId == MDA_SURFACE_CLASS_SILK_SATIN)
        {
            float width = surface.Roughness * surface.Roughness;
            float ribbon = smoothstep(1.0 - width * 0.16, 1.0 - width * 0.08, nh);
            // Fibers catch a grazing key, not a frontal mirror glint. Fade over
            // the same angular width as the cloth lobe.
            float grazing = smoothstep(0.0, width, 1.0 - dot(L, surface.View));
            float3 fiber = sqrt(saturate(surface.Albedo)) * surface.Sheen;
            lampSpec += lightColor * fiber * (grazing * ribbon * ndotl * min(intensity, MDA_NATIVE_SPECULAR_LIMIT));
        }
    }
    return lampSpec;
}

// Silky smooth head-anchored anime hair angel-ring ribbon.
float3 MdaV2EvaluateDirectionCHairAngelRing(
    DrawConstantsData mat, float3 worldPos, float3 strand, float3 N, float3 L, float3 V,
    float3 albedo, float3 lightColor, out float hairShade)
{
    float3 radial = SafeNormalize(worldPos - mat.FaceCenterWorld.xyz, N);
    float3 up = SafeNormalize(cross(mat.FaceBasisForward.xyz, mat.FaceBasisRight.xyz), float3(0, 1, 0));
    float3 H = SafeNormalize(L + V, up);
    float elevation = dot(radial, up);
    float side = dot(radial, mat.FaceBasisRight.xyz);
    float az = atan2(side, dot(radial, mat.FaceBasisForward.xyz) + 1e-6);
    float wave = sin(az * 6.0 + 0.8 * dot(strand, up)) * 0.014 + cos(az * 11.0 - 0.5 * dot(N, up)) * 0.008;
    float center = clamp(0.40 + 0.26 * dot(H, up), 0.28, 0.64);
    float localBend = dot(strand, H) * 0.065 + dot(N - radial, up) * 0.045;
    // A crown sets the broad shape. Individual locks deflect the reflection
    // within the width of that ribbon, remaining continuous at material seams.
    float roughness = clamp(mat.SurfacePbrParams0.y, 0.08, 0.95);
    float slope = dot(N - radial, up);
    float strandWeight = mat.StylizedLightParams.z <= 0.5 ? saturate(mat.SurfacePbrParams0.w) : 0.0;
    const float ribbonWidth = 0.068;
    localBend += strandWeight * ribbonWidth * slope * rsqrt(slope * slope + roughness * roughness);
    float d = abs(elevation - center - localBend + 0.085 * side * side + wave);
    float core = 1.0 - smoothstep(0.016, ribbonWidth, d);
    float secondary = 1.0 - smoothstep(0.022, 0.095, abs(elevation - (center - 0.085) - localBend * 0.7 + 0.075 * side * side + wave * 0.8));
    float falloff = smoothstep(-0.35, 0.45, dot(radial, L)) * smoothstep(-0.08, 0.48, dot(radial, V));
    float locks = lerp(0.55, 1.0, smoothstep(-0.05, 0.65, dot(N, H)));
    if (mat.StylizedLightParams.z <= 0.5)
    {
        // The crown gives a continuous envelope, but a strand reflects most
        // strongly perpendicular to its tangent. Keep the secondary lobe soft.
        float th = dot(strand, H);
        float fiber = pow(saturate(1.0 - th * th), rcp(roughness * roughness));
        float alignment = saturate(dot(N, H));
        float lobe = fiber * pow(alignment, rcp(roughness * roughness));
        float envelope = saturate(dot(SafeNormalize(lerp(N, radial, roughness), N), H));
        float alignmentWeight = envelope * envelope;
        core *= lerp(1.0, lobe * alignmentWeight, strandWeight);
        secondary *= lerp(1.0, sqrt(lobe), strandWeight);
        locks *= lerp(1.0, alignmentWeight, strandWeight);
    }
    float strength = g_LightingFeedback.w * falloff * locks;
    hairShade = 1.0 - (1.0 - core) * secondary * saturate(strength)
        * saturate(LuminanceRec709(lightColor)) * smoothstep(0.0, 0.12, dot(N, V)) * 0.14;
    float3 coreTint = lerp(float3(1.0, 0.99, 0.98), saturate(albedo) * 0.35 + 0.65, 0.25);
    float3 secTint = lerp(float3(1.0, 0.98, 0.97), saturate(albedo) * 0.55 + 0.45, 0.45);
    return lightColor * (coreTint * (core * 1.85) + secTint * (secondary * 0.32)) * strength;
}

// Broad dyed reflection from a curved bundle. Resolve the half-vector
// around the strand separately from its elevation along the strand.
float3 MdaV2HairFiberReflection(DrawConstantsData mat, float3 N, float3 T, float3 V,
    float3 L, float3 albedo, float3 incident)
{
    float3 H = SafeNormalize(L + V, N);
    float ht = dot(H, T);
    float3 transverse = SafeNormalize(H - T * ht, N);
    float roughness = clamp(mat.SurfacePbrParams0.y, 0.08, 0.95);
    float across = pow(saturate(dot(N, transverse)), rcp(roughness * roughness));
    float along = pow(saturate(1.0 - ht * ht), rcp(roughness));
    float illuminated = smoothstep(-0.08, 0.34, dot(N, L));
    float3 fiberTint = sqrt(saturate(albedo));
    float strength = mat.SurfacePbrParams0.w * g_LightingFeedback.w;
    return incident * fiberTint * (across * along * illuminated * strength);
}

float3 MdaV2EvaluateHairStrandIbl(
    DrawConstantsData mat, float3 strandT, float3 shadingN, float3 viewDir, MdaV2ReflectionLight source,
    float litFactor)
{
    float gain = g_PbrIblParams.y;
    if (mat.SurfacePbrParams0.z <= 1e-4 || gain <= 0.0)
        return 0.0;

    float3 bentN = MdaV2ComputeAnisoBentNormal(shadingN, viewDir, strandT, mat.SurfacePbrParams0.w);
    float3 R = reflect(-viewDir, bentN);
    float roughness = clamp(mat.SurfacePbrParams0.y, 0.08, 0.95);
    float ndotv = max(dot(shadingN, viewDir), 1e-4);

    float3 ibl = MdaV2SampleSpecularIbl(R, roughness, true, source);
    float3 envBrdf = MdaV2EnvBrdfApprox(float3(0.05, 0.05, 0.05), roughness, ndotv);
    float litGate = smoothstep(0.08, 0.50, litFactor);
    float skyEdge = smoothstep(-0.30, 0.78, R.y) * (1.0 - smoothstep(0.18, 0.78, ndotv));
    litGate = max(litGate, skyEdge);
    return ibl * envBrdf * (mat.SurfacePbrParams0.z * gain * 1.15 * litGate);
}

// Per-surface-class prefiltered / studio specular IBL evaluation for Direction C materials.
float3 MdaV2EvaluateClassSpecularIbl(
    uint surfaceClass,
    float3 shadingN,
    float3 viewDir,
    float3 T,
    float3 f0,
    float3 baseAlbedo,
    float albedoLuma,
    float roughness,
    float specularIblWeight,
    float anisotropy,
    float sheen,
    float clearCoat,
    float litFactor,
    float pigment,
    bool isCharacter,
    MdaV2ReflectionLight source,
    bool automaticCloth,
    float3 sphereSpec)
{
    float rawNdotv = dot(shadingN, viewDir);
    float charIblScale = isCharacter ? g_PbrIblParams.y : 1.0;
    if (charIblScale <= 0.0 || specularIblWeight <= 1e-4 || rawNdotv <= 0.0)
        return float3(0.0, 0.0, 0.0);

    float ndotv = max(rawNdotv, 1e-4);
    float3 bentN = (abs(anisotropy) > 1e-4 && surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN)
        ? MdaV2ComputeAnisoBentNormal(shadingN, viewDir, T, anisotropy)
        : shadingN;
    float3 R = reflect(-viewDir, bentN);
    float3 envRadiance = MdaV2SampleSpecularIbl(R, roughness, isCharacter, source);
    float3 envBrdf = MdaV2EnvBrdfApprox(f0, roughness, ndotv);
    float iblLitMod = isCharacter ? lerp(0.55, 1.0, saturate(litFactor)) : 1.0;
    float horizon = R.y + dot(R, source.Direction) * 0.18;
    float softness = 0.045 + roughness * 0.23;
    float ribbon = 1.0 - smoothstep(softness, softness * 2.4, abs(horizon - 0.27));
    float upper = smoothstep(0.48, 0.88, horizon);

    float3 iblSpec = envRadiance * envBrdf * specularIblWeight;
    if (surfaceClass == MDA_SURFACE_CLASS_METAL)
    {
        float valley = smoothstep(-0.42, -0.06, horizon);
        float contrast = lerp(0.18, 1.35, valley) * (1.0 - smoothstep(0.02, 0.20, horizon))
            + 2.2 * ribbon + 0.75 * upper;
        iblSpec *= contrast * lerp(0.65, 1.30, smoothstep(0.02, 0.36, albedoLuma)) * lerp(1.0, 0.18, pigment);
    }
    else if (surfaceClass == MDA_SURFACE_CLASS_LEATHER)
    {
        float3 coatEnv = MdaV2SampleSpecularIbl(R, MDA_LEATHER_COAT_ROUGHNESS, isCharacter, source);
        float band = 1.0 - smoothstep(0.015, 0.12, abs(horizon - 0.32));
        float coatFresnel = pow(saturate(1.0 - ndotv), 4.0);
        float baseScale = lerp(0.25, 0.10, source.RoomWeight);
        float coat = clearCoat * (0.004 + 0.72 * band + 0.05 * upper + 0.55 * coatFresnel);
        iblSpec = iblSpec * baseScale + coatEnv * coat;
    }
    else if (surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN)
    {
        float pearl = 1.0 - smoothstep(0.04, 0.38, abs(horizon - 0.48));
        float3 fiber = lerp(0.30, 1.0, sqrt(saturate(baseAlbedo)));
        float silkFresnel = pow(saturate(1.0 - ndotv), 3.0);
        iblSpec = iblSpec * (0.45 + 0.65 * pearl) + envRadiance * fiber * sheen * (0.20 * pearl + 0.22 * silkFresnel);
    }
    else if (surfaceClass == MDA_SURFACE_CLASS_GEM_GLASS)
    {
        float gemFresnel = pow(saturate(1.0 - ndotv), 3.0);
        iblSpec *= 1.0 + clearCoat * (ribbon * 2.2 + gemFresnel);
    }
    else if (surfaceClass == MDA_SURFACE_CLASS_CLOTH || surfaceClass == MDA_SURFACE_CLASS_DEFAULT)
    {
        float clothFresnel = pow(saturate(1.0 - ndotv), 3.5);
        float darkClothGuard = lerp(0.35, 1.0, smoothstep(0.03, 0.30, albedoLuma));
        iblSpec = iblSpec * 0.45 + envRadiance * (0.06 * clothFresnel * sheen * darkClothGuard);
        if (automaticCloth)
        {
            // Dark fibres show a broad grazing reflection. The authored additive
            // sphere and base IBL already spend part of the same reflection budget.
            float band = 1.0 - smoothstep(0.0, softness * 2.4, abs(horizon - 0.27));
            // The hemispherical Schlick average F0 + (1 - F0) / 21 sets the
            // broad fibre response. A multiply map masks this lobe once, at
            // composition. A stronger additive-sphere cue may raise its budget.
            float fiberF0 = LuminanceRec709(f0);
            float reflectance = max(specularIblWeight, fiberF0 + (1.0 - fiberF0) / 21.0);
            // The horizon alone cannot describe a vertical fold. Evaluate
            // the orientation of each fold against the dominant reflection
            // using the same GGX width as the textile, normalized at its peak.
            float3 H = SafeNormalize(source.Direction + viewDir, shadingN);
            float nh = saturate(dot(shadingN, H));
            float fold = MdaV2DistributionGgx(nh, roughness) / MdaV2DistributionGgx(1.0, roughness);
            float weave = sheen * reflectance * (1.0 - darkClothGuard);
            float gain = iblLitMod * charIblScale;
            float3 horizonLight = envRadiance * (band * (1.0 - roughness * roughness));
            float3 foldLight = source.Color * (fold * saturate(litFactor));
            float3 target = max(horizonLight, foldLight) * (weave * gain);
            float3 base = iblSpec * gain;
            float spent = LuminanceRec709(base + sphereSpec);
            return base + target * saturate(1.0 - spent / max(LuminanceRec709(target), 1e-5));
        }
    }
    else if (surfaceClass == MDA_SURFACE_CLASS_SKIN)
    {
        iblSpec *= 0.25;
    }
    return iblSpec * (iblLitMod * charIblScale);
}

// Preserve the authored PMX lobe, with a satin band and a narrow core on stylized surfaces.
float MdaV2PmxHighlight(float ndoth, float shininess, bool stylize)
{
    float raw = ndoth > 1e-5 ? pow(ndoth, shininess) : 0.0;
    if (!stylize || shininess <= 1.5)
        return raw;
    return smoothstep(0.18, 0.62, raw) * 0.16 + smoothstep(0.42, 0.78, raw) * 0.38;
}

// Unified Direction C Stylized Pseudo-PBR evaluation for Cloth, Skin, Leather, SilkSatin, LaceSheer, Metal, GemGlass, Stage, and Default.
float3 MdaV2EvaluateSurfacePbr(
    DrawConstantsData mat,
    MdaV2PbrSurface surface,
    float3 nativePbrSpec,
    float3 shadingN,
    float3 lightDir,
    float3 directColor,
    float3 activeSpecLight,
    MdaV2ReflectionLight source,
    float litFactor,
    float shadowVis,
    bool isCharacter,
    float response,
    float pigment,
    float3 sphereMask)
{
    uint surfaceClass = mat.SurfacePbrMeta.x;
    // HARD LINE: Face and Eye never enter PBR specular/IBL.
    if (surfaceClass == MDA_SURFACE_CLASS_FACE || surfaceClass == MDA_SURFACE_CLASS_EYE)
        return float3(0.0, 0.0, 0.0);

    float3 viewDir = surface.View;
    float3 baseAlbedo = surface.Albedo;
    float roughness = surface.Roughness;
    float specularIblWeight = max(mat.SurfacePbrParams0.z, 0.0);
    float anisotropy = surface.Anisotropy;
    float sheen = surface.Sheen;
    float clearCoat = surface.ClearCoat;
    float translucency = saturate(mat.SurfacePbrParams1.z);
    float specColorLuma = LuminanceRec709(max(mat.SpecularAndPower.rgb, 0.0));

    float3 H = SafeNormalize(lightDir + viewDir, shadingN);
    float directPeak = max(directColor.r, max(directColor.g, directColor.b));
    float sphereResidualScale = MdaV2ComputeSphereAddResidualScale(mat, surfaceClass, isCharacter);

    float shininess = max(mat.SpecularAndPower.w, 1.0);
    float ndoth = saturate(dot(shadingN, H));
    float3 sphere = MdaV2EvaluateStylizedSphereAddSpecular(
        mat, shadingN, viewDir, H, activeSpecLight, litFactor, directPeak);
    float3 neutralSpec = 0.0;
    if (response < 1.0)
    {
        float specRaw = MdaV2PmxHighlight(ndoth, shininess, isCharacter && mat.MaterialMeta.x != MDA_ROLE_METAL);
        if (isCharacter && surfaceClass == MDA_SURFACE_CLASS_SKIN && shininess > 1.5)
            specRaw *= 0.25;
        neutralSpec = mat.SpecularAndPower.rgb * activeSpecLight * (specRaw * litFactor) + sphere;
        if (response <= 0.0)
            return neutralSpec;
    }

    float rawNdotv = dot(shadingN, viewDir);
    if (isCharacter && rawNdotv <= 0.0)
        return 0.0;
    float ndotl = saturate(dot(shadingN, lightDir));

    float3 T = surface.T, B = surface.B;
    float3 f0 = surface.F0;
    float3 specTint = surface.SpecTint;
    float albedoLuma = LuminanceRec709(max(baseAlbedo, 0.0));
    float directStrengthScale = (surfaceClass == MDA_SURFACE_CLASS_SKIN) ? 0.14
        : (surfaceClass == MDA_SURFACE_CLASS_METAL) ? 2.00
        : (surfaceClass == MDA_SURFACE_CLASS_LEATHER) ? 1.75
        : (surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN) ? 1.40
        : (surfaceClass == MDA_SURFACE_CLASS_GEM_GLASS) ? 1.50
        : (surfaceClass == MDA_SURFACE_CLASS_LACE_SHEER) ? 0.65
        : (surfaceClass == MDA_SURFACE_CLASS_CLOTH) ? 0.38
        : (surfaceClass == MDA_SURFACE_CLASS_DEFAULT) ? 0.35
        : 0.55;
    float directShadowGate = saturate(shadowVis);
    float3 directSpec = MdaV2EvaluateDirectBrdf(
        surfaceClass, shadingN, viewDir, lightDir, T, B, f0, roughness, anisotropy, sheen, clearCoat, translucency,
        baseAlbedo, specTint, activeSpecLight * (directStrengthScale * directShadowGate), ndotl);

    if (surfaceClass == MDA_SURFACE_CLASS_METAL && rawNdotv > 1e-4)
    {
        float metalSparkle = smoothstep(0.91, 0.995, dot(shadingN, H)) * 1.2 * litFactor;
        directSpec += f0 * activeSpecLight * metalSparkle;
    }

    // Modulate authored PMX specular accent for Default/Cloth/Leather/Metal when Material.Specular > 0
    if (specColorLuma > 1e-4 && surfaceClass != MDA_SURFACE_CLASS_SKIN && rawNdotv > 1e-4)
    {
        float pmxRaw = MdaV2PmxHighlight(ndoth, shininess,
            isCharacter && surfaceClass != MDA_SURFACE_CLASS_METAL && surfaceClass != MDA_SURFACE_CLASS_GEM_GLASS);
        directSpec = max(directSpec, mat.SpecularAndPower.rgb * activeSpecLight * (pmxRaw * litFactor));
    }

    // Specular IBL (prefiltered sky cubemap or studio fallback)
    float3 sphereSpec = sphere * sphereResidualScale;
    // Preserve the authored specular accent handled above. Only supply a
    // missing textile lobe, never stack a second one on top of that accent.
    bool automaticCloth = isCharacter && surfaceClass == MDA_SURFACE_CLASS_CLOTH
        && specColorLuma <= 1e-4 && MdaV2UsesAutomaticShading(mat);
    float3 iblSpec = MdaV2EvaluateClassSpecularIbl(
        surfaceClass, shadingN, viewDir, T, f0, baseAlbedo, albedoLuma, roughness,
        specularIblWeight, anisotropy, sheen, clearCoat, litFactor, pigment, isCharacter, source, automaticCloth, sphereSpec);

    float3 totalRawSpec = directSpec + iblSpec + nativePbrSpec;
    if (isCharacter)
    {
        float ceiling = (surfaceClass == MDA_SURFACE_CLASS_METAL || surfaceClass == MDA_SURFACE_CLASS_GEM_GLASS) ? 3.00
            : (surfaceClass == MDA_SURFACE_CLASS_LEATHER || surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN) ? 2.00
            : 1.35;
        float3 spec = MdaV2CompressStylizedSpecular(directColor, totalRawSpec, ceiling) + sphereSpec;
        float pigmentPeak = max(baseAlbedo.r, max(baseAlbedo.g, baseAlbedo.b));
        // A dyed base tints broad reflections. Leave bright coat glints neutral.
        if (surfaceClass == MDA_SURFACE_CLASS_LEATHER || surfaceClass == MDA_SURFACE_CLASS_SILK_SATIN)
        {
            float3 dye = saturate(baseAlbedo / max(pigmentPeak, 1e-5));
            spec *= lerp(sqrt(dye), 1.0, smoothstep(0.0, 0.1, LuminanceRec709(spec)));
        }
        else if (pigment > 0.0)
        {
            float3 hue = saturate(baseAlbedo / max(pigmentPeak, 0.015));
            spec *= lerp(1.0, 0.10 + 0.65 * hue, pigment);
        }
        return lerp(neutralSpec, spec * sphereMask, response);
    }
    return lerp(neutralSpec, max(totalRawSpec + sphereSpec, 0.0) * sphereMask, response);
}

#endif
