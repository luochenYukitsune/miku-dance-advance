// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"
#include "SurfaceContract.hlsli"
#include "MaterialCommon.hlsli"

// M4 Smooth-Normal, Distance-Scaled, Lightweight Pre-Outline Pass:
// - Extrudes inverted hull along angle-blended Smooth Normal (falls back to vertex normal on thin double-sided edges).
// - Applies resolution-aware isotropic pixel extrusion with closeDamp * farTaper distance scaling derived from [minClipW, maxClipW].
// - Lightweight Outline PS samples cutout alpha (diffuse, vertex color, SubTextureMultiply, ToonAlpha) + tinted outline color (ZERO PSSurface re-run!).
// - Writes SemanticMask with MDA_ROLE_OUTLINE | MDA_SEM_SHIELD_SSAO | MDA_SEM_IS_OUTLINE and high ReactiveMask.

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
    float4 Position     : SV_POSITION;
    // Match the base pass for partially covered cutout pixels.
    centroid float2 Uv           : TEXCOORD0;
    float4 CurrClip     : TEXCOORD1;
    float4 PrevClip     : TEXCOORD2;
    float3 WorldPos     : TEXCOORD3;
    float3 WorldN       : TEXCOORD4;
    centroid float2 AdditionalUv : TEXCOORD5;
    float3 CoverageN    : TEXCOORD6;
    noperspective float InkCoverage : TEXCOORD7;
    centroid float4 VertexColor  : COLOR0;
};

struct OutlineMRT
{
    float4 ColorHdr     : SV_Target0;
    float4 WorldNormal  : SV_Target1;
    float2 Velocity     : SV_Target2;
    float4 SemanticMask : SV_Target3;
};

VSOut VSOutline(VSIn input, uint vertexId : SV_VertexID)
{
    VSOut o;
    float4 worldPos = mul(float4(input.Position, 1.0), g_Draw.World);
    float4 prevWorldPos = mul(float4(input.PrevPosition, 1.0), g_Draw.PrevWorld);

    float3 rawN = SafeNormalize(input.Normal, float3(0.0, 1.0, 0.0));
#ifdef MDA_V2_HAS_VERTEX_EXTRAS
    float3 extrudeLocal = rawN;
    if ((g_Draw.MaterialMeta.z & MDA_MAT_USE_SMOOTH_NORMAL_OUTLINE) != 0u && dot(input.SmoothNormal, input.SmoothNormal) > 1e-8)
    {
        float3 smoothN = SafeNormalize(input.SmoothNormal, rawN);
        float align = dot(smoothN, rawN);
        extrudeLocal = SafeNormalize(lerp(rawN, smoothN, smoothstep(-0.35, 0.05, align)), rawN);
    }
    float vertexWeight = input.OutlineWeight;
    o.VertexColor = input.VertexColor;
#else
    float3 extrudeLocal = rawN;
    float vertexWeight = 1.0;
    o.VertexColor = float4(1.0, 1.0, 1.0, 1.0);
#endif

    float3 worldN = mul(float4(extrudeLocal, 0.0), g_Draw.NormalWorld).xyz;
    worldN = dot(worldN, worldN) > 1e-12 ? normalize(worldN) : float3(0.0, 1.0, 0.0);

    float4 clipPos = mul(worldPos, g_ViewProjection);
    float4 prevClipPos = mul(prevWorldPos, g_PrevViewProjection);
    float4 unextrudedClipPos = clipPos;

    // Isotropic pixel-space normal projection avoids 16:9 aspect stretching.
    float4 clipNormal4 = mul(float4(worldN, 0.0), g_ViewProjection);
    float2 pxNormal2 = clipNormal4.xy * g_ViewportMetrics.xy;
    float pnLenSq = dot(pxNormal2, pxNormal2);

    // MMD-scale distance curve respecting g_OutlineGlobal.yz without crushing lines at portrait distances.
    float absW = max(abs(clipPos.w), 0.05);
    float minW = max(g_OutlineGlobal.y, 0.05);
    float maxW = max(g_OutlineGlobal.z, minW + 0.05);
    float refNear = max(minW * 2.0, 1.0);
    float refFar = max(maxW * 2.8, 28.0);
    float closeDamp = saturate(absW / refNear);
    float farTaper = lerp(1.0, 0.52, smoothstep(refFar * 0.65, refFar * 3.2, absW));
    float distanceScale = (g_CameraEyeAndOrtho.w > 0.5) ? 1.0 : (closeDamp * farTaper);
    float resScale = clamp(sqrt(g_ViewportMetrics.y / 1080.0), 0.78, 1.85);
    float baseWidthPx = clamp(g_Draw.OutlineColorAndWidth.w * resScale * distanceScale, 0.0, 8.0);
    float widthPx = min(baseWidthPx * max(g_OutlineGlobal.x, 0.0) * max(vertexWeight, 0.0), 48.0);

    // A subpixel inverted hull can miss entire runs of pixel centres.
    // Spread its ink over a pixel and carry the covered fraction through
    // premultiplied blending. MSAA already estimates this per sample.
    o.InkCoverage = 1.0;
    if ((g_Draw.MaterialMeta.z & MDA_MAT_SINGLE_SAMPLE_OUTLINE) != 0u)
    {
        // Keep the authored opacity of reference-width ink in smaller
        // viewports. Resolution scaling already narrows its footprint.
        o.InkCoverage = saturate(widthPx / min(resScale, 1.0));
        if (widthPx > 0.0)
            widthPx = max(widthPx, 1.0);
    }

    // Extrude in full 4D clip space (proportional z/w along clipNormal4) so sloped coplanar surfaces keep
    // identical surface depth before the back-push instead of flattening dz/dx and bleeding through.
    float extrudeScale = pnLenSq > 1e-10 ? (widthPx * 2.0 * rsqrt(pnLenSq)) * clipPos.w : 0.0;
    if (clipPos.w > 0.0 && clipNormal4.w != 0.0)
    {
        // The perspective divide also moves off-axis vertices when extrusion
        // changes W. For scale s the pixel displacement is
        // s * slopePx / (clipPos.w + s * clipNormal4.w).
        float2 ndc = clipPos.xy / clipPos.w;
        float2 slope = clipNormal4.xy - ndc * clipNormal4.w;
        float slopePx = 0.5 * length(slope * g_ViewportMetrics.xy);
        float denominator = slopePx - widthPx * clipNormal4.w;
        if (denominator > 0.0)
            extrudeScale = min(extrudeScale, widthPx * clipPos.w / denominator);
        if (clipNormal4.w < 0.0)
        {
            float maxScale = (0.9 * clipPos.w) / max(-clipNormal4.w, 1e-6);
            extrudeScale = min(extrudeScale, maxScale);
        }
    }
    clipPos += clipNormal4 * extrudeScale;
#ifdef MDA_STANDARD_Z
    clipPos.z += 0.000015 * clipPos.w;
    if (unextrudedClipPos.z <= clipPos.w && clipPos.w > 0.0)
        clipPos.z = min(clipPos.z, clipPos.w);
#else
    clipPos.z -= 0.000015 * clipPos.w;
    if (unextrudedClipPos.z >= 0.0 && clipPos.w > 0.0)
        clipPos.z = max(clipPos.z, 0.0);
#endif

    o.Position = clipPos;
    o.CurrClip = unextrudedClipPos;
    o.PrevClip = prevClipPos;
    o.WorldPos = worldPos.xyz;
    o.WorldN = worldN;
    o.CoverageN = SafeNormalize(mul(float4(input.Normal, 0.0), g_Draw.NormalWorld).xyz, float3(0.0, 1.0, 0.0));
    o.Uv = input.Uv;
    o.AdditionalUv = input.Uv;
    if (g_Draw.LightReceiverMeta.w != MDA_INVALID_RESOURCE)
        o.AdditionalUv = asfloat(g_RawBuf[NonUniformResourceIndex(g_Draw.LightReceiverMeta.w)].Load2(vertexId * 64u));
    return o;
}

#ifdef MDA_V2_HAS_PLUGIN_OUTLINE
#include "PluginV2Outline.hlsli"
#endif

float EvaluateOutlineCutoutAlpha(VSOut input, out float3 baseTint)
{
    uint matFlags = g_Draw.MaterialMeta.z;
    float alpha = g_Draw.BaseColor.a;
    baseTint = g_Draw.BaseColor.rgb;
    if ((matFlags & MDA_MAT_HAS_DIFFUSE_TEX) != 0u && g_Draw.TexIndices0.x != MDA_INVALID_RESOURCE)
    {
        float4 texel = SampleBindless2D(g_Draw.TexIndices0.x, g_Draw.TexIndices1.z, input.Uv);
        texel.rgb = MdaV2MorphDiffuseColor(g_Draw, texel.rgb);
        alpha *= texel.a;
        baseTint *= texel.rgb;
    }
    if ((matFlags & MDA_MAT_HAS_VERTEX_COLOR) != 0u)
    {
        baseTint *= saturate(input.VertexColor.rgb);
        alpha *= saturate(input.VertexColor.a);
    }
    if ((matFlags & MDA_MAT_SUB_TEXTURE_MULTIPLY) != 0u && g_Draw.TexIndices0.z != MDA_INVALID_RESOURCE)
    {
        alpha *= SampleBindless2D(g_Draw.TexIndices0.z, g_Draw.TexIndices1.z, input.AdditionalUv).a;
    }
    return MdaV2ClipGeometricCoverage(g_Draw, saturate(alpha), input.CoverageN);
}

OutlineMRT PSOutline(VSOut input)
{
    float3 baseTint;
    float alpha = EvaluateOutlineCutoutAlpha(input, baseTint);

    // Subtle colored anime outline modulated by scene ambient floor so outlines never glow in dark rooms.
    float3 outlineColor = max(g_Draw.OutlineColorAndWidth.rgb, 0.0);
    float3 envScale = saturate(g_PrimaryLightColorAndFloor.rgb * g_PrimaryLightDirAndStrength.w * 0.5 + MdaV2AmbientTint(MdaV2SkyCharacter(g_Draw.MaterialMeta.z)) * 0.5 + g_PrimaryLightColorAndFloor.w);
    float minFloorScalar = min(0.16, max(g_PrimaryLightColorAndFloor.w, 0.0) * 3.0);
    float3 minFloor = float3(minFloorScalar, minFloorScalar, minFloorScalar);
    float3 tinted;
    if ((g_Draw.MaterialMeta.z & MDA_MAT_EXPLICIT_OUTLINE_COL) != 0u)
    {
        tinted = outlineColor * max(envScale, minFloor);
    }
    else
    {
        float3 baseSrgb = LinearToSrgbExact(saturate(baseTint));
        float3 darkenedLinear = SrgbToLinearExact(saturate(baseSrgb * 0.42 + 0.02));
        if (g_Draw.MaterialMeta.x == MDA_ROLE_FACE)
            darkenedLinear *= float3(1.06, 0.88, 0.84);
        tinted = lerp(outlineColor, darkenedLinear, 0.25) * max(envScale, minFloor);
    }
#ifdef MDA_V2_HAS_PLUGIN_OUTLINE
    MdaV2OutlineInput oIn;
    oIn.WorldPosition = input.WorldPos;
    oIn.WorldNormal = SafeNormalize(input.WorldN, float3(0.0, 1.0, 0.0));
    oIn.Uv = input.Uv;
    oIn.VertexColor = input.VertexColor;
    oIn.SemanticRole = g_Draw.MaterialMeta.x;
    tinted = max(MdaV2EvaluateOutlineColor(oIn, g_Draw), 0.0);
#endif

    OutlineMRT o;
    float outlineAlpha = saturate(g_Draw.OutlineParams.x);
    float outAlpha = saturate(alpha * outlineAlpha) * input.InkCoverage;
    clip(outAlpha - 0.004);
    o.ColorHdr = float4(SanitizeHdr(tinted) * outAlpha, outAlpha);
    o.WorldNormal = float4(SafeNormalize(input.WorldN, float3(0.0, 1.0, 0.0)), 1.0);
    o.Velocity = ComputeVelocityPixels(input.CurrClip, input.PrevClip);
    // Shield outline from SSAO and DepthRim, and mark high ReactiveMask for TAA/upscaler crispness!
    o.SemanticMask = EncodeSemanticMask(
        MDA_ROLE_OUTLINE,
        MDA_SEM_SHIELD_SSAO | MDA_SEM_IS_OUTLINE,
        0.90,
        0.0, g_Draw.MaterialMeta.z);
    return o;
}

void PSOutlineDepth(VSOut input)
{
    float alpha = MdaV2SampleCutoutAlpha(g_Draw, input.Uv, input.AdditionalUv, input.VertexColor);
    alpha = MdaV2ClipGeometricCoverage(g_Draw, alpha, input.CoverageN);

    float outlineAlpha = saturate(g_Draw.OutlineParams.x);
    float outAlpha = saturate(alpha * outlineAlpha) * input.InkCoverage;
    clip(outAlpha - 0.004);
}
