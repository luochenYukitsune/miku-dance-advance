#ifndef MDA_MODERN_V2_COMMON_HLSLI
#define MDA_MODERN_V2_COMMON_HLSLI

#include "ShaderInterop.hlsli"

static const float MDA_PI = 3.14159265359;

struct FullscreenVSOut
{
    float4 Position : SV_POSITION;
    float2 Uv       : TEXCOORD0;
};

FullscreenVSOut FullscreenVSMain(uint vertexId : SV_VertexID)
{
    FullscreenVSOut o;
    o.Uv = float2((vertexId << 1) & 2, vertexId & 2);
    o.Position = float4(o.Uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

float3 SafeNormalize(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    if (!(lenSq > 1e-12) || isnan(lenSq) || isinf(lenSq))
        return fallback;
    return v * rsqrt(lenSq);
}

float3 SanitizeHdr(float3 c)
{
    bool3 bad = isnan(c) | isinf(c);
    float3 finite = float3(bad.x ? 0.0 : c.x, bad.y ? 0.0 : c.y, bad.z ? 0.0 : c.z);
    return clamp(finite, 0.0, 64.0);
}

float LuminanceRec709(float3 linearRgb)
{
    return dot(linearRgb, float3(0.2126, 0.7152, 0.0722));
}

float3 SrgbToLinearExact(float3 srgb)
{
    float3 c = clamp(srgb, 0.0, 1.0);
    float3 lo = c / 12.92;
    float3 hi = pow(max((c + 0.055) / 1.055, 1e-7), 2.4);
    return float3(c.x <= 0.04045 ? lo.x : hi.x, c.y <= 0.04045 ? lo.y : hi.y, c.z <= 0.04045 ? lo.z : hi.z);
}

float3 LinearToSrgbExact(float3 lin)
{
    float3 c = clamp(lin, 0.0, 1.0);
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(max(c, 1e-7), 1.0 / 2.4) - 0.055;
    return saturate(float3(c.x <= 0.0031308 ? lo.x : hi.x, c.y <= 0.0031308 ? lo.y : hi.y, c.z <= 0.0031308 ? lo.z : hi.z));
}

float InterleavedGradientNoise(float2 pixelCoord)
{
    float3 magic = float3(0.06711056, 0.00583715, 52.9829189);
    return frac(magic.z * frac(dot(pixelCoord, magic.xy)));
}

float3 ComputeViewDirection(float3 worldPos)
{
    // Orthographic-safe view vector: prevents Fresnel/Rim distortion under orthographic camera!
    if (g_CameraEyeAndOrtho.w > 0.5)
        return SafeNormalize(-g_CameraForwardAndNear.xyz, float3(0.0, 0.0, -1.0));
    return SafeNormalize(g_CameraEyeAndOrtho.xyz - worldPos, float3(0.0, 0.0, -1.0));
}

float3 ReconstructWorldPosition(float2 uv, float deviceDepth)
{
    float4 clipPos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, deviceDepth, 1.0);
    float4 world = mul(clipPos, g_InvViewProjection);
    return world.xyz / max(abs(world.w), 1e-6) * (world.w < 0.0 ? -1.0 : 1.0);
}

float LinearizeDepthFromWorldPos(float3 worldPos)
{
    return dot(worldPos - g_CameraEyeAndOrtho.xyz, g_CameraForwardAndNear.xyz);
}

float2 ComputeVelocityPixels(float4 currClip, float4 prevClip)
{
    if (currClip.w <= 1e-5 || prevClip.w <= 1e-5)
        return float2(0.0, 0.0);
    float2 currNdc = currClip.xy / currClip.w;
    float2 prevNdc = prevClip.xy / prevClip.w;
    // Remove camera projection jitter from velocity so static geometry yields 0 motion.
    float2 currUv = float2(0.5 + 0.5 * currNdc.x, 0.5 - 0.5 * currNdc.y) - g_JitterParams.xy * g_ViewportMetrics.zw;
    float2 prevUv = float2(0.5 + 0.5 * prevNdc.x, 0.5 - 0.5 * prevNdc.y) - g_JitterParams.zw * g_ViewportMetrics.zw;
    return (prevUv - currUv) * g_ViewportMetrics.xy;
}

float3 ClampSaturationAndBrightness(float3 color, float maxLuma, float maxSat)
{
    float luma = max(LuminanceRec709(color), 1e-5);
    float3 chroma = color - luma;
    float sat = length(chroma) / max(luma, 0.05);
    if (sat > maxSat)
        color = luma + chroma * (maxSat / sat);
    float finalLuma = LuminanceRec709(color);
    if (finalLuma > maxLuma && finalLuma > 1e-5)
        color *= (maxLuma / finalLuma);
    return max(color, 0.0);
}

float3 MdaV2EvaluateStylizedOutlineColor(
    uint semanticRole,
    float2 uv,
    DrawConstantsData drawData,
    float satBoost,
    float valScale,
    float minFloor,
    float faceValScale,
    float3 faceWarmTint,
    float envMinFloor)
{
    float3 outlineLinear;
    if ((drawData.MaterialMeta.z & MDA_MAT_EXPLICIT_OUTLINE_COL) != 0u)
    {
        outlineLinear = max(drawData.OutlineColorAndWidth.rgb, 0.0);
    }
    else
    {
        float3 baseTint = max(drawData.BaseColor.rgb, 0.0);
        if ((drawData.MaterialMeta.z & MDA_MAT_HAS_DIFFUSE_TEX) != 0u && drawData.TexIndices0.x != MDA_INVALID_RESOURCE)
        {
            float3 texRgb = SampleBindless2DLevel(drawData.TexIndices0.x, drawData.TexIndices1.z, uv, 0.0).rgb;
            if ((drawData.MaterialMeta.z & MDA_MAT_HAS_TEXTURE_MORPH) != 0u)
                texRgb = max(texRgb * drawData.DiffuseMulFactor.rgb + drawData.DiffuseAddFactor.rgb, 0.0);
            baseTint *= texRgb;
        }
        float3 srgbBase = LinearToSrgbExact(saturate(baseTint));
        float luma = LuminanceRec709(srgbBase);
        float3 boosted = max(lerp(float3(luma, luma, luma), srgbBase, satBoost), 0.0);
        float effectiveScale = (semanticRole == MDA_ROLE_FACE) ? faceValScale : valScale;
        float3 roleTint = (semanticRole == MDA_ROLE_FACE) ? faceWarmTint : float3(1.0, 1.0, 1.0);
        float3 inkSrgb = saturate((boosted * effectiveScale + minFloor) * roleTint);
        outlineLinear = SrgbToLinearExact(inkSrgb);
    }

    float3 envScale = saturate(g_PrimaryLightColorAndFloor.rgb * g_PrimaryLightDirAndStrength.w * 0.5
        + g_AmbientTintAndStrength.rgb * 0.5 + g_PrimaryLightColorAndFloor.w);
    return SanitizeHdr(outlineLinear * max(envScale, float3(envMinFloor, envMinFloor, envMinFloor)));
}

#endif
