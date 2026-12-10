#ifndef MDA_MODERN_V2_MATERIAL_COMMON_HLSLI
#define MDA_MODERN_V2_MATERIAL_COMMON_HLSLI

#include "Common.hlsli"
#include "SurfaceContract.hlsli"

// Applies PMX Diffuse texture color morph factors matching OriginalTextureMorph.hlsl::MorphDiffuse.
// Raw sampled alpha remains independent of the texture-color accumulator W.
float3 MdaV2MorphDiffuseColor(DrawConstantsData mat, float3 sampleColor)
{
    if ((mat.MaterialMeta.z & MDA_MAT_HAS_TEXTURE_MORPH) == 0u)
        return sampleColor;
    float weight = mat.DiffuseMulFactor.a + mat.DiffuseAddFactor.a;
    float3 weighted = (sampleColor * mat.DiffuseMulFactor.rgb + mat.DiffuseAddFactor.rgb) * weight;
    return max(weighted + (1.0 - weight), 0.0);
}

// Applies PMX Toon texture color morph factors matching D3D12OriginalStyleRenderer.ResolveTextureMorphToon.
float3 MdaV2MorphToonColor(DrawConstantsData mat, float3 sampleColor)
{
    if ((mat.MaterialMeta.z & MDA_MAT_HAS_TEXTURE_MORPH) == 0u)
        return sampleColor;
    return max(sampleColor * mat.ToonMulFactor.rgb + mat.ToonAddFactor.rgb, 0.0);
}

// Samples diffuse albedo in linear light space (textures uploaded as R8G8B8A8_UNorm_SRgb with linear mipmaps),
// applying PMX texture morph factors and optional PMX 2.1 vertex color.
float4 MdaV2SampleLinearAlbedo(DrawConstantsData mat, float2 uv, float4 vertexColor)
{
    float4 texel = float4(1.0, 1.0, 1.0, 1.0);
    if ((mat.MaterialMeta.z & MDA_MAT_HAS_DIFFUSE_TEX) != 0u && mat.TexIndices0.x != MDA_INVALID_RESOURCE)
    {
        texel = SampleBindless2D(mat.TexIndices0.x, mat.TexIndices1.z, uv);
        texel.rgb = MdaV2MorphDiffuseColor(mat, texel.rgb);
    }

    float4 baseCol = mat.BaseColor * texel;
    if ((mat.MaterialMeta.z & MDA_MAT_HAS_VERTEX_COLOR) != 0u)
    {
        baseCol.rgb *= SrgbToLinearExact(saturate(vertexColor.rgb));
        baseCol.a *= saturate(vertexColor.a);
    }
    return float4(max(baseCol.rgb, 0.0), saturate(baseCol.a));
}

// Applies PMX Sphere/SubTexture color morph factors matching OriginalTextureMorph.hlsl.
float3 MdaV2MorphSphereColor(DrawConstantsData mat, float3 sampleColor, bool additive)
{
    if ((mat.MaterialMeta.z & MDA_MAT_HAS_TEXTURE_MORPH) == 0u)
        return sampleColor;
    float alpha = mat.SphereMulFactor.a + mat.SphereAddFactor.a;
    float3 weighted = (sampleColor * mat.SphereMulFactor.rgb + mat.SphereAddFactor.rgb) * alpha;
    return max(additive ? weighted : weighted + (1.0 - alpha), 0.0);
}

// Computes sphere-map UV using world-space normal basis when (g_FrameFeatureFlags.w & 2u) != 0,
// or g_SphereRotation normal projection otherwise.
float2 MdaV2ComputeSphereMapUv(float3 worldNormal)
{
    float3 projN = ((g_FrameFeatureFlags.w & 2u) != 0u)
        ? SafeNormalize(worldNormal, float3(0.0, 0.0, -1.0))
        : SafeNormalize(mul(float4(worldNormal, 0.0), g_SphereRotation).xyz, float3(0.0, 0.0, -1.0));
    return float2(0.5 * projN.x + 0.5, -0.5 * projN.y + 0.5);
}

// Applies PMX Multiply / Add sphere map in linear space; .spa/.sph NEVER modify material alpha.
float3 MdaV2ApplySphereMap(DrawConstantsData mat, float3 albedoLinear, float3 worldNormal, out float sphereAlpha)
{
    sphereAlpha = 1.0;
    uint mflags = mat.MaterialMeta.z;
    bool mulMode = (mflags & MDA_MAT_SPHERE_MULTIPLY) != 0u;
    bool addMode = (mflags & MDA_MAT_SPHERE_ADD) != 0u;
    if ((!mulMode && !addMode) || mat.TexIndices0.z == MDA_INVALID_RESOURCE)
        return albedoLinear;

    float2 sphereUv = MdaV2ComputeSphereMapUv(worldNormal);
    float4 sp = SampleBindless2D(mat.TexIndices0.z, MDA_SAMPLER_LINEAR_CLAMP, sphereUv);
    float3 morphed = MdaV2MorphSphereColor(mat, sp.rgb, addMode);

    if (mulMode)
        return albedoLinear * morphed;
    // Additive sphere maps are clamped moderately in HDR to preserve cel-shaded palette stability.
    return albedoLinear + min(morphed, float3(2.0, 2.0, 2.0));
}

// Applies PMX UV1 SubTexture in linear space (multiply or additive over primary albedo).
// SubTextureAdd never modifies alpha; SubTextureMultiply preserves albedoSample.a unless explicit cutout mode is active.
float3 MdaV2ApplySubTexture(DrawConstantsData mat, float3 albedoLinear, float2 additionalUv, out float subTexAlpha)
{
    subTexAlpha = 1.0;
    uint mflags = mat.MaterialMeta.z;
    bool mulMode = (mflags & MDA_MAT_SUB_TEXTURE_MULTIPLY) != 0u;
    bool addMode = (mflags & MDA_MAT_SUB_TEXTURE_ADD) != 0u;
    if ((!mulMode && !addMode) || mat.TexIndices0.z == MDA_INVALID_RESOURCE)
        return albedoLinear;

    float4 sub = SampleBindless2D(mat.TexIndices0.z, mat.TexIndices1.z, additionalUv);
    if (mulMode)
        subTexAlpha = sub.a;
    float3 morphed = MdaV2MorphSphereColor(mat, sub.rgb, addMode);
    if (addMode)
        return max(albedoLinear + morphed, 0.0);
    return max(albedoLinear * morphed, 0.0);
}

// Modulates alpha by primary directional lit factor and PMX toon texture alpha weight for UV1 SubTexture materials.
float MdaV2ApplySubTextureToonAlpha(DrawConstantsData mat, float alpha, uint matFlags, float rawNdotL, float shadowVis)
{
    if ((matFlags & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u
        && (matFlags & MDA_MAT_HAS_DIFFUSE_TEX) != 0u)
    {
        float subTexLit = saturate(rawNdotL * 3.0) * shadowVis;
        float toonWeight = saturate(mat.ToonMulFactor.a + mat.ToonAddFactor.a);
        if (subTexLit < 1.0 && toonWeight < 0.999)
            alpha *= subTexLit + toonWeight * (1.0 - subTexLit);
    }
    return alpha;
}

// Samples unified base raster alpha (BaseColor.a * DiffuseTex.a * VertexColor.a * SubTextureMultiply.a).
// Regular .sph/.spa and SubTextureAdd never modify alpha.
float MdaV2SampleCutoutAlpha(DrawConstantsData mat, float2 uv, float2 additionalUv, float4 vertexColor)
{
    uint matFlags = mat.MaterialMeta.z;
    float alpha = mat.BaseColor.a;
    if ((matFlags & MDA_MAT_HAS_DIFFUSE_TEX) != 0u && mat.TexIndices0.x != MDA_INVALID_RESOURCE)
        alpha *= SampleBindless2D(mat.TexIndices0.x, mat.TexIndices1.z, uv).a;
    if ((matFlags & MDA_MAT_HAS_VERTEX_COLOR) != 0u)
        alpha *= saturate(vertexColor.a);
    if ((matFlags & MDA_MAT_SUB_TEXTURE_MULTIPLY) != 0u && mat.TexIndices0.z != MDA_INVALID_RESOURCE)
        alpha *= SampleBindless2D(mat.TexIndices0.z, mat.TexIndices1.z, additionalUv).a;
    return saturate(alpha);
}

float MdaV2ResolveEffectiveCutoff(DrawConstantsData mat)
{
    float cutoff = mat.EmissionAndCutoff.w;
    return ((mat.MaterialMeta.z & MDA_MAT_IS_ALPHA_TEST) != 0u || cutoff > 0.0) ? max(cutoff, 0.004) : 0.004;
}

void MdaV2ApplyCutoutClip(DrawConstantsData mat, float alpha)
{
    uint matFlags = mat.MaterialMeta.z;
    float cutoff = mat.EmissionAndCutoff.w;
    if ((matFlags & MDA_MAT_IS_TRANSLUCENT) == 0u || cutoff > 0.01)
    {
        clip(alpha - MdaV2ResolveEffectiveCutoff(mat));
    }
    else if (alpha <= 0.001)
    {
        discard;
    }
}

// Geometry uses authored alpha plus the unoccluded PMX toon response. Visibility from the
// chosen style's lighting/shadow algorithm may still modulate blend alpha, never coverage.
float MdaV2ClipGeometricCoverage(DrawConstantsData mat, float alpha, float3 worldNormal)
{
    float3 normal = SafeNormalize(worldNormal, float3(0.0, 1.0, 0.0));
    float3 lightDir = SafeNormalize(g_PrimaryLightDirAndStrength.xyz, float3(0.0, 1.0, 0.0));
    float coverage = MdaV2ApplySubTextureToonAlpha(mat, alpha, mat.MaterialMeta.z, dot(normal, lightDir), 1.0);
    MdaV2ApplyCutoutClip(mat, coverage);
    return coverage;
}

// Samples the full PMX ToonTexture ramp curve (in linear space via sRGB texture) or falls back to ToonShadowColor.
float3 MdaV2SampleToonRamp(DrawConstantsData mat, float litFactor)
{
    float t = saturate(litFactor);
    if ((mat.MaterialMeta.z & MDA_MAT_USE_PMX_TOON_RAMP) != 0u && mat.TexIndices0.y != MDA_INVALID_RESOURCE)
    {
        // Matches V1 Mesh.hlsl and SceneToonRampMetadata:
        // - Authored vertical MMD toon (e.g. ToonUvTransform = (0, -1, 0.5, 1)): t=1 -> v=0 (lit top), t=0 -> v=1 (shadow bottom).
        // - 1D horizontal CommonPreset 256x1 (ToonUvTransform = (1, 0, 0, 0.5)): t=0 -> u=0 (shadow left), t=1 -> u=1 (lit right).
        float2 uv = saturate(t * mat.ToonUvTransform.xy + mat.ToonUvTransform.zw);
        float3 rampSample = max(SampleBindless2DLevel(mat.TexIndices0.y, mat.TexIndices1.w, uv, 0.0).rgb, 0.0);
        return MdaV2MorphToonColor(mat, rampSample);
    }

    // Crisp cel step with controllable softness + optional shadow hue shift.
    float sharpness = max(mat.ToonShadowColorAndSharp.w, 1.0);
    float cel = saturate(smoothstep(0.5 - 0.5 / sharpness, 0.5 + 0.5 / sharpness, t));
    return lerp(mat.ToonShadowColorAndSharp.rgb, float3(1.0, 1.0, 1.0), cel);
}

// M3 Ellipsoidal Head-Normal Blend for ordinary PMX Face materials without a FaceSDF texture.
// Compresses the vertical radial axis (0.45x) so overhead lighting never creates clay-ball chin shading
// while lateral lighting produces a clean vertical anime cheek plane.
float3 MdaV2BlendFaceSphereNormal(float3 worldPos, float3 geoNormal, float3 headCenter, float blendWeight)
{
    float3 safeGeo = SafeNormalize(geoNormal, float3(0.0, 1.0, 0.0));
    if (blendWeight <= 1e-4)
        return safeGeo;
    float3 radial = worldPos - headCenter;
    float3 ellipRadial = float3(radial.x, radial.y * 0.45, radial.z);
    float lenSq = dot(ellipRadial, ellipRadial);
    if (lenSq < 1e-6)
        return safeGeo;
    float3 sphereN = ellipRadial * rsqrt(lenSq);
    return SafeNormalize(lerp(safeGeo, sphereN, saturate(blendWeight)), safeGeo);
}

// Analytical 2D anime FaceSDF cel lighting with 1.5px fwidth hard cut (zero 3D nose/eyelid artifacts):
// Evaluates screen-space derivatives (fwidth) unconditionally BEFORE any branch/return so quad lanes
// stay synchronized; callers must invoke this in non-divergent flow before clip/discard and material branches.
float MdaV2EvaluateAnimeFaceCel(DrawConstantsData mat, float3 worldPos, float3 lightDir, float aaScale = 1.15)
{
    float3 headFwd = SafeNormalize(mat.FaceBasisForward.xyz, float3(0.0, 0.0, -1.0));
    float3 rawRight = mat.FaceBasisRight.xyz;
    float3 orthoRight = rawRight - headFwd * dot(rawRight, headFwd);
    float3 fallbackUp = abs(headFwd.y) < 0.98 ? float3(0.0, 1.0, 0.0) : float3(0.0, 0.0, 1.0);
    float3 fallbackRight = SafeNormalize(cross(fallbackUp, headFwd), float3(1.0, 0.0, 0.0));
    float3 headRight = SafeNormalize(orthoRight, fallbackRight);
    float3 headUp = SafeNormalize(cross(headFwd, headRight), float3(0.0, 1.0, 0.0));
    if (headUp.y < 0.0)
        headUp = -headUp;

    float3 radial = worldPos - mat.FaceCenterWorld.xyz;
    float rLen = max(length(radial), 1e-4);
    float u = clamp((dot(radial, headRight) / rLen) / 0.45, -1.2, 1.2);
    float v = clamp((dot(radial, headUp) / rLen) / 0.40, -1.2, 1.2);

    float2 lightProj = float2(dot(lightDir, headRight), dot(lightDir, headFwd));
    float lightLenSq = dot(lightProj, lightProj);
    bool validLightProj = (lightLenSq > 1e-4) && !isnan(lightLenSq) && !isinf(lightLenSq);
    float2 lightXZ = validLightProj ? (lightProj * rsqrt(lightLenSq)) : float2(0.0, 1.0);
    float uSigned = u * (lightXZ.x >= 0.0 ? 1.0 : -1.0);
    float lightAngle01 = acos(clamp(lightXZ.y, -1.0, 1.0)) / MDA_PI;

    float eyeTerm = (v - 0.25) / 0.28;
    float eyeMask = exp(-(eyeTerm * eyeTerm));
    float cheekTerm = (v + 0.12) / 0.26;
    float cheekMask = exp(-(cheekTerm * cheekTerm));
    float jawMask = smoothstep(-0.25, -0.85, v);
    // Gentle center-bridge lightness curve prevents a ruler-straight vertical split down the nose and philtrum while keeping 3/4 & side cheeks crisp.
    float midlineSoft = 0.055 * exp(-(u * u) * 5.0) * (1.0 - smoothstep(-0.35, 0.35, v));
    float threshold = saturate(0.71 + uSigned * 0.36 + 0.10 * eyeMask - 0.075 * cheekMask - 0.06 * jawMask + midlineSoft);
    float sdf = threshold - lightAngle01;

    float fw = fwidth(sdf);
    if (!validLightProj)
        return 1.0;

    float aa = clamp(fw * max(aaScale, 0.1), 0.004, 0.026);
    return smoothstep(-aa, aa, sdf);
}

// M4 Warm Terminator Band + Cool/Warm Shadow Hue Shift for cel-shaded surfaces.
float3 MdaV2ApplyTerminatorAndShadowHue(float3 shadedColor, float3 baseAlbedo, float litFactor, float terminatorStrength, float shadowHueShift, bool isSkinOrFace)
{
    // Subtle warm subsurface terminator band right around the lit/shadow transition (~0.45..0.55),
    // scaled softly by shaded scene energy so dim interiors or dark pockets never show orange blotches.
    float bandDist = abs(litFactor - 0.5) * 5.2;
    float band = saturate(1.0 - bandDist * bandDist);
    band = band * band * (3.0 - 2.0 * band);
    float energyGate = smoothstep(0.02, 0.35, LuminanceRec709(shadedColor));
    float3 warmTint = isSkinOrFace ? float3(1.0, 0.46, 0.28) : float3(1.0, 0.64, 0.44);
    float3 result = shadedColor + baseAlbedo * warmTint * (band * energyGate * terminatorStrength * (isSkinOrFace ? 0.85 : 0.52));

    // Gentle cool/warm shadow hue shift in shadowed areas only (preserves lit固有色 cleanly).
    float shadowMask = saturate(1.0 - litFactor * 1.4);
    if (abs(shadowHueShift) > 1e-4 && shadowMask > 1e-4)
    {
        float3 coolShift = float3(1.0 - shadowHueShift * 0.6, 1.0 - shadowHueShift * 0.15, 1.0 + shadowHueShift * 0.85);
        float3 warmShift = float3(1.0 + (-shadowHueShift) * 0.7, 1.0 + (-shadowHueShift) * 0.2, 1.0 - (-shadowHueShift) * 0.55);
        float3 shiftMul = shadowHueShift >= 0.0 ? coolShift : warmShift;
        result *= lerp(float3(1.0, 1.0, 1.0), shiftMul, shadowMask);
    }
    return max(result, 0.0);
}

// Computes hair strand tangent preferring screen-space UV V-direction (precomputed ddx/ddy, matching V1 PmxGenericHair)
// blended with a smooth pole-safe head-crown / world-Up continuous strand tangent to eliminate UV-seam fragmentation.
float3 MdaV2ComputeHairStrandTangent(
    float3 worldPos,
    float3 n,
    float3 dpdx,
    float3 dpdy,
    float2 duvdx,
    float2 duvdy,
    float3 headCenterWorld = float3(0.0, 0.0, 0.0))
{
    float3 uvTangent = float3(0.0, 1.0, 0.0);
    bool hasUvTangent = false;
    float uvScale = max(max(abs(duvdx.x), abs(duvdx.y)), max(abs(duvdy.x), abs(duvdy.y)));
    if (uvScale > 1e-6)
    {
        float2 ux = duvdx / uvScale;
        float2 uy = duvdy / uvScale;
        float det = ux.x * uy.y - ux.y * uy.x;
        if (abs(det) > 1e-7)
        {
            float3 tangent = dpdy * ux.x - dpdx * uy.x;
            float tScale = max(abs(tangent.x), max(abs(tangent.y), abs(tangent.z)));
            if (tScale > 1e-8)
            {
                tangent /= tScale;
                tangent -= n * dot(n, tangent);
                float len2 = dot(tangent, tangent);
                if (len2 > 1e-10)
                {
                    uvTangent = tangent * rsqrt(len2);
                    hasUvTangent = true;
                }
            }
        }
    }

    float3 upProj = float3(0.0, 1.0, 0.0) - n * n.y;
    float3 upTangent = (dot(upProj, upProj) > 1e-6)
        ? SafeNormalize(upProj, float3(0.0, 0.0, 1.0))
        : SafeNormalize(float3(0.0, 0.0, 1.0) - n * n.z, float3(1.0, 0.0, 0.0));

    float3 crownTangent = upTangent;
    float3 radial = worldPos - headCenterWorld;
    float radialLenSq = dot(radial, radial);
    if (dot(headCenterWorld, headCenterWorld) > 1e-6 && radialLenSq > 0.0025 && radialLenSq < 1600.0)
    {
        float3 radialOut = radial * rsqrt(radialLenSq);
        float3 meridian = float3(0.0, 1.0, 0.0) - radialOut * radialOut.y;
        float3 meridianProj = (dot(meridian, meridian) > 1e-6)
            ? SafeNormalize(meridian - n * dot(n, meridian), upTangent)
            : upTangent;
        float3 alignedUp = (dot(upTangent, meridianProj) < 0.0) ? -upTangent : upTangent;
        float crownWeight = smoothstep(0.05, 0.25, length(radialOut.xz));
        crownTangent = SafeNormalize(lerp(alignedUp, meridianProj, crownWeight), meridianProj);
    }

    if (hasUvTangent)
    {
        float alignAbs = abs(dot(uvTangent, crownTangent));
        float uvWeight = smoothstep(0.35, 0.85, alignAbs) * 0.24;
        if (dot(uvTangent, crownTangent) < 0.0)
            uvTangent = -uvTangent;
        return SafeNormalize(lerp(crownTangent, uvTangent, uvWeight), crownTangent);
    }
    return crownTangent;
}

// Legacy overload computing derivatives directly (callers must invoke in non-divergent flow).
float3 MdaV2ComputeHairStrandTangent(float3 worldPos, float2 uv, float3 n, float3 headCenterWorld = float3(0.0, 0.0, 0.0))
{
    float3 dpdx = ddx(worldPos);
    float3 dpdy = ddy(worldPos);
    float2 duvdx = ddx(uv);
    float2 duvdy = ddy(uv);
    return MdaV2ComputeHairStrandTangent(worldPos, n, dpdx, dpdy, duvdx, duvdy, headCenterWorld);
}

float3 MdaV2EvaluateHairKajiyaKayCore(
    float3 strandT,
    float3 n,
    float3 lightDir,
    float3 viewDir,
    float3 baseAlbedo,
    float3 specColor,
    float  strength,
    float  litVisibility,
    float  highlightWidth,
    float3 headCenterWorld = float3(0.0, 0.0, 0.0),
    float3 worldPos = float3(0.0, 0.0, 0.0))
{
    if (strength <= 1e-4)
        return float3(0.0, 0.0, 0.0);

    // Blend per-lock geometric normal softly toward a smooth head-crown radial normal so adjacent bangs and hair cards
    // form one continuous, silky angel-ring ribbon instead of breaking into polygonal blocks.
    float3 macroN = n;
    float3 radial = worldPos - headCenterWorld;
    float radialLenSq = dot(radial, radial);
    float fiberBreakup = 1.0;
    if (dot(headCenterWorld, headCenterWorld) > 1e-6 && radialLenSq > 0.0025 && radialLenSq < 1600.0)
    {
        float3 radialOut = radial * rsqrt(radialLenSq);
        float alignOut = dot(n, radialOut);
        macroN = SafeNormalize(lerp(n, radialOut, 0.56 * smoothstep(-0.20, 0.45, alignOut)), n);
        float az = atan2(radialOut.z, radialOut.x);
        float fiber = 0.5 + 0.5 * cos(az * 26.0 + n.y * 4.0);
        fiberBreakup = 0.84 + 0.16 * fiber;
    }

    float3 h = SafeNormalize(lightDir + viewDir, macroN);
    float3 tPrimary = SafeNormalize(strandT + macroN * 0.08, strandT);
    float3 tSecondary = SafeNormalize(strandT - macroN * 0.15, strandT);

    float width = clamp(highlightWidth, 0.06, 0.65);

    float tdh1 = dot(tPrimary, h);
    float sinTH1Sq = saturate(1.0 - tdh1 * tdh1);
    float expCore = clamp(24.0 / max(width * 2.4, 0.18), 16.0, 96.0);
    float band1 = pow(max(sinTH1Sq, 1e-5), expCore) * 0.90;

    float tdh2 = dot(tSecondary, h);
    float sinTH2Sq = saturate(1.0 - tdh2 * tdh2);
    float expWide = clamp(8.5 / max(width * 2.4, 0.18), 5.0, 28.0);
    float band2 = pow(max(sinTH2Sq, 1e-5), expWide) * 0.24;

    float ndotlMask = smoothstep(-0.08, 0.34, dot(macroN, lightDir));
    float ndotvMask = smoothstep(-0.04, 0.42, dot(macroN, viewDir)) * smoothstep(-0.06, 0.32, dot(macroN, h));
    float litGate = smoothstep(0.16, 0.58, saturate(litVisibility));
    float3 baseTint = lerp(max(baseAlbedo, float3(0.0, 0.0, 0.0)) * 0.50 + 0.50, float3(1.0, 0.99, 0.97), 0.58);
    float3 specRef = lerp(baseTint, max(specColor, 0.08) * 0.55 + 0.45, 0.30);
    return specRef * ((band1 + band2) * fiberBreakup * strength * ndotlMask * ndotvMask * litGate);
}

// Smooth soft-knee HDR headroom compression for hair highlights (strictly bounded below default Bloom 1.05+ soft-knee
// so pastel hair stays bloom-free while preserving silky highlight peaks without flat-top slab clipping).
float3 MdaV2ApplyBoundedHairSpecular(float3 directColor, float3 rawHairSpec, float shadowVis = 1.0)
{
    float3 safeSpec = max(rawHairSpec, 0.0);
    float shadowGate = smoothstep(0.16, 0.62, shadowVis);
    safeSpec *= shadowGate;

    float specPeak = max(safeSpec.r, max(safeSpec.g, safeSpec.b));
    if (specPeak <= 1e-5)
        return float3(0.0, 0.0, 0.0);

    float directPeak = max(directColor.r, max(directColor.g, directColor.b));
    float hairHeadroom = lerp(0.18, 1.0, saturate(1.075 - directPeak));
    float3 weighted = safeSpec * hairHeadroom;
    float wPeak = specPeak * hairHeadroom;
    float budget = max(1.075 - directPeak, 0.0);
    if (budget <= 1e-5)
        return float3(0.0, 0.0, 0.0);

    float compressedPeak = (budget * wPeak) / (wPeak + budget * 0.60);
    return weighted * (compressedPeak / max(wPeak, 1e-5));
}

// Smooth, concentric-ring-free stylized additive SphereMap accent helper shared across V2 Style Plugins.
float3 MdaV2EvaluateStylizedSphereAddSpecular(
    DrawConstantsData drawData,
    float3 shadingN,
    float3 viewDir,
    float3 halfVec,
    float3 lightColor,
    float  litFactor,
    float  directPeak)
{
    if ((drawData.MaterialMeta.z & MDA_MAT_SPHERE_ADD) == 0u || drawData.TexIndices0.z == MDA_INVALID_RESOURCE)
        return float3(0.0, 0.0, 0.0);

    float2 sphUv = MdaV2ComputeSphereMapUv(shadingN);
    float3 sph = max(SampleBindless2DLevel(drawData.TexIndices0.z, MDA_SAMPLER_LINEAR_CLAMP, sphUv, 0.0).rgb, 0.0);
    float sphLuma = LuminanceRec709(sph);
    float sphGate = smoothstep(0.005, 0.04, sphLuma);
    if (sphGate <= 1e-4)
        return float3(0.0, 0.0, 0.0);

    float celGain = lerp(0.45, 1.10, smoothstep(0.06, 0.35, sphLuma));
    float litGate = smoothstep(0.14, 0.62, litFactor);
    float specPow = pow(max(dot(shadingN, halfVec), 0.0), 28.0);
    float specCore = smoothstep(0.28, 0.60, specPow) * 0.14 + smoothstep(0.52, 0.86, specPow) * 0.28;
    float metalRim = pow(1.0 - saturate(abs(dot(shadingN, viewDir))), 3.0) * smoothstep(0.04, 0.18, sphLuma) * 0.08;
    float3 specTint = lerp(float3(1.0, 1.0, 1.0), SafeNormalize(max(sph, 1e-3), float3(1.0, 1.0, 1.0)), 0.35);
    float sphHeadroom = lerp(0.22, 1.0, saturate(1.14 - directPeak));
    return (min(sph, float3(1.15, 1.15, 1.15)) * (celGain * 0.45) + specTint * ((specCore + metalRim) * saturate(sphLuma * 2.0)))
        * (sphGate * litGate * sphHeadroom) * lightColor;
}

// M4 Soft Anisotropic Hair Specular (precomputed-derivative overload: callers hoist ddx/ddy BEFORE clip/discard and branches).
float3 MdaV2EvaluateHairAnisotropicSpecular(
    float3 worldPos,
    float3 worldNormal,
    float3 lightDir,
    float3 viewDir,
    float3 baseAlbedo,
    float3 specColor,
    float  strength,
    float  litVisibility,
    float  highlightWidth,
    float3 headCenterWorld,
    float3 worldDx,
    float3 worldDy,
    float2 uvDx,
    float2 uvDy)
{
    if (strength <= 1e-4)
        return float3(0.0, 0.0, 0.0);
    float3 n = SafeNormalize(worldNormal, float3(0.0, 1.0, 0.0));
    float3 strandT = MdaV2ComputeHairStrandTangent(worldPos, n, worldDx, worldDy, uvDx, uvDy, headCenterWorld);
    return MdaV2EvaluateHairKajiyaKayCore(strandT, n, lightDir, viewDir, baseAlbedo, specColor, strength, litVisibility, highlightWidth, headCenterWorld, worldPos);
}

// Legacy 11-argument overload (computes ddx/ddy directly; callers must invoke in non-divergent flow).
float3 MdaV2EvaluateHairAnisotropicSpecular(
    float3 worldPos,
    float2 uv,
    float3 worldNormal,
    float3 lightDir,
    float3 viewDir,
    float3 baseAlbedo,
    float3 specColor,
    float  strength,
    float  litVisibility,
    float  highlightWidth = 0.24,
    float3 headCenterWorld = float3(0.0, 0.0, 0.0))
{
    float3 n = SafeNormalize(worldNormal, float3(0.0, 1.0, 0.0));
    // Always evaluate UV tangent BEFORE early-out so ddx/ddy stay uniform across quads.
    float3 strandT = MdaV2ComputeHairStrandTangent(worldPos, uv, n, headCenterWorld);
    return MdaV2EvaluateHairKajiyaKayCore(strandT, n, lightDir, viewDir, baseAlbedo, specColor, strength, litVisibility, highlightWidth, headCenterWorld, worldPos);
}

// Backward-compatible 7-argument overload using world-Up strand tangent.
float3 MdaV2EvaluateHairAnisotropicSpecular(
    float3 worldNormal,
    float3 lightDir,
    float3 viewDir,
    float3 baseAlbedo,
    float3 specColor,
    float  strength,
    float  litVisibility)
{
    if (strength <= 1e-4)
        return float3(0.0, 0.0, 0.0);

    float3 n = SafeNormalize(worldNormal, float3(0.0, 1.0, 0.0));
    float3 upAxis = abs(n.y) < 0.95 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 sideT = SafeNormalize(cross(upAxis, n), float3(1.0, 0.0, 0.0));
    float3 strandT = SafeNormalize(cross(n, sideT), float3(0.0, 1.0, 0.0));
    return MdaV2EvaluateHairKajiyaKayCore(strandT, n, lightDir, viewDir, baseAlbedo, specColor, strength, litVisibility, 0.24);
}

#endif
