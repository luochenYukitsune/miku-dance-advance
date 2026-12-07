#include "Common.hlsli"
#include "SurfaceContract.hlsli"

// M4 Smooth-Normal, Distance-Scaled, Lightweight Pre-Outline Pass:
// - Extrudes inverted hull along angle-blended Smooth Normal (falls back to vertex normal on thin double-sided edges).
// - Applies resolution-aware isotropic pixel extrusion with closeDamp * farTaper distance scaling derived from [minClipW, maxClipW].
// - Lightweight Outline PS samples ONLY diffuse alpha for cutout + tinted outline color (ZERO PSSurface re-run!).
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
    float4 Position : SV_POSITION;
    float2 Uv       : TEXCOORD0;
    float4 CurrClip : TEXCOORD1;
    float4 PrevClip : TEXCOORD2;
    float3 WorldPos : TEXCOORD3;
    float3 WorldN   : TEXCOORD4;
    float4 VertexColor : COLOR0;
};

struct OutlineMRT
{
    float4 ColorHdr     : SV_Target0;
    float4 WorldNormal  : SV_Target1;
    float2 Velocity     : SV_Target2;
    float4 SemanticMask : SV_Target3;
};

VSOut VSOutline(VSIn input)
{
    VSOut o;
    float4 worldPos = mul(float4(input.Position, 1.0), g_Draw.World);
    float4 prevWorldPos = mul(float4(input.PrevPosition, 1.0), g_Draw.PrevWorld);

    float3 rawN = SafeNormalize(input.Normal, float3(0.0, 1.0, 0.0));
#ifdef MDA_V2_HAS_VERTEX_EXTRAS
    float3 extrudeLocal = rawN;
    if ((g_Draw.MaterialMeta.z & MDA_MAT_HAS_SMOOTH_NORMAL) != 0u && dot(input.SmoothNormal, input.SmoothNormal) > 1e-8)
    {
        float3 smoothN = SafeNormalize(input.SmoothNormal, rawN);
        float align = dot(smoothN, rawN);
        extrudeLocal = SafeNormalize(lerp(rawN, smoothN, smoothstep(0.10, 0.45, align)), rawN);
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
    float2 dirPx = pnLenSq > 1e-10 ? pxNormal2 * rsqrt(pnLenSq) : float2(0.0, 0.0);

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
    float widthPx = clamp(g_Draw.OutlineColorAndWidth.w * max(g_OutlineGlobal.x, 0.0) * max(vertexWeight, 0.0) * resScale * distanceScale, 0.0, 6.0);
    float2 ndcOffset = dirPx * (widthPx * 2.0 * g_ViewportMetrics.zw);

    clipPos.xy += ndcOffset * clipPos.w;
    clipPos.z += 0.000015 * clipPos.w;

    o.Position = clipPos;
    o.CurrClip = unextrudedClipPos;
    o.PrevClip = prevClipPos;
    o.WorldPos = worldPos.xyz;
    o.WorldN = worldN;
    o.Uv = input.Uv;
    return o;
}

#ifdef MDA_V2_HAS_PLUGIN_OUTLINE
#include "PluginV2Outline.hlsli"
#endif

OutlineMRT PSOutline(VSOut input)
{
    // Lightweight Outline PS: ONLY sample diffuse alpha for cutout — ZERO full surface lighting!
    float alpha = g_Draw.BaseColor.a;
    float3 baseTint = g_Draw.BaseColor.rgb;
    if ((g_Draw.MaterialMeta.z & MDA_MAT_HAS_DIFFUSE_TEX) != 0u && g_Draw.TexIndices0.x != MDA_INVALID_RESOURCE)
    {
        float4 texel = SampleBindless2D(g_Draw.TexIndices0.x, g_Draw.TexIndices1.z, input.Uv);
        if ((g_Draw.MaterialMeta.z & MDA_MAT_HAS_TEXTURE_MORPH) != 0u)
        {
            float weight = g_Draw.DiffuseMulFactor.a + g_Draw.DiffuseAddFactor.a;
            float3 weighted = (texel.rgb * g_Draw.DiffuseMulFactor.rgb + g_Draw.DiffuseAddFactor.rgb) * weight;
            texel.rgb = max(weighted + (1.0 - weight), 0.0);
        }
        alpha *= texel.a;
        baseTint *= texel.rgb;
    }
    if ((g_Draw.MaterialMeta.z & MDA_MAT_HAS_VERTEX_COLOR) != 0u)
    {
        baseTint *= saturate(input.VertexColor.rgb);
        alpha *= saturate(input.VertexColor.a);
    }
    float cutoff = max(g_Draw.EmissionAndCutoff.w, 0.01);
    clip(alpha - cutoff);

    // Subtle colored anime outline modulated by scene ambient floor so outlines never glow in dark rooms.
    float3 outlineColor = max(g_Draw.OutlineColorAndWidth.rgb, 0.0);
    float3 envScale = saturate(g_PrimaryLightColorAndFloor.rgb * g_PrimaryLightDirAndStrength.w * 0.5 + g_AmbientTintAndStrength.rgb * 0.5 + g_PrimaryLightColorAndFloor.w);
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
    float outAlpha = saturate(alpha * outlineAlpha);
    clip(outAlpha - 0.004);
    o.ColorHdr = float4(SanitizeHdr(tinted) * outAlpha, outAlpha);
    o.WorldNormal = float4(SafeNormalize(input.WorldN, float3(0.0, 1.0, 0.0)), 1.0);
    o.Velocity = ComputeVelocityPixels(input.CurrClip, input.PrevClip);
    // Shield outline from SSAO and DepthRim, and mark high ReactiveMask for TAA/upscaler crispness!
    o.SemanticMask = EncodeSemanticMask(
        MDA_ROLE_OUTLINE,
        MDA_SEM_SHIELD_SSAO | MDA_SEM_IS_OUTLINE,
        0.90,
        0.0);
    return o;
}
