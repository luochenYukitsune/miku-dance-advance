#include "Common.hlsli"

// M3 Shadow Depth & Hair Depth Pre-Pass shader with Alpha Cutout support.
// Used for:
// - Per-Character Shadow Map (PCSM)
// - Scene CSM cascades (2-3)
// - Screen-Space Hair Depth Pre-Pass (Hair materials only)
// RootConstants g_RootU0.x selects projection mode:
//   0 = PCSM (g_PcsmLightViewProj)
//   1 = CSM Cascade 0
//   2 = CSM Cascade 1
//   3 = CSM Cascade 2
//   4 = Camera ViewProjection (Hair Depth Pre-Pass)

cbuffer DrawCB : register(b2, space0)
{
    DrawConstantsData g_Draw;
};

struct VSIn
{
    float3 Position : POSITION;
    float3 Normal   : NORMAL;
    float2 Uv       : TEXCOORD0;
};

struct VSOut
{
    float4 Position     : SV_POSITION;
    float2 Uv           : TEXCOORD0;
    float2 AdditionalUv : TEXCOORD1;
};

float4x4 SelectProjection(uint mode)
{
    if (mode == 0u) return g_PcsmLightViewProj;
    if (mode == 1u) return g_CsmLightViewProj0;
    if (mode == 2u) return g_CsmLightViewProj1;
    if (mode == 3u) return g_CsmLightViewProj2;
    if (mode == 5u && g_NativeShadowMeta.y != MDA_INVALID_RESOURCE)
        return LoadBindlessMatrix4x4(g_NativeShadowMeta.y, g_RootU0.y);
    return g_ViewProjection;
}

VSOut VSDepth(VSIn input, uint vertexId : SV_VertexID)
{
    VSOut o;
    float4 worldPos = mul(float4(input.Position, 1.0), g_Draw.World);
    o.Position = mul(worldPos, SelectProjection(g_RootU0.x));
    o.Uv = input.Uv;
    o.AdditionalUv = input.Uv;
    if (g_Draw.LightReceiverMeta.w != MDA_INVALID_RESOURCE)
        o.AdditionalUv = asfloat(g_RawBuf[NonUniformResourceIndex(g_Draw.LightReceiverMeta.w)].Load2(vertexId * 64u));
    return o;
}

void PSDepthCutout(VSOut input)
{
    float alpha = g_Draw.BaseColor.a;
    if ((g_Draw.MaterialMeta.z & MDA_MAT_HAS_DIFFUSE_TEX) != 0u && g_Draw.TexIndices0.x != MDA_INVALID_RESOURCE)
    {
        float4 texel = SampleBindless2D(g_Draw.TexIndices0.x, g_Draw.TexIndices1.z, input.Uv);
        if ((g_Draw.MaterialMeta.z & MDA_MAT_HAS_TEXTURE_MORPH) != 0u)
            texel.a = saturate(texel.a * g_Draw.DiffuseMulFactor.a + g_Draw.DiffuseAddFactor.a);
        alpha *= texel.a;
    }
    if ((g_Draw.MaterialMeta.z & (MDA_MAT_SUB_TEXTURE_MULTIPLY | MDA_MAT_SUB_TEXTURE_ADD)) != 0u && g_Draw.TexIndices0.z != MDA_INVALID_RESOURCE)
    {
        alpha *= SampleBindless2D(g_Draw.TexIndices0.z, g_Draw.TexIndices1.z, input.AdditionalUv).a;
    }
    float cutoff = max(g_Draw.EmissionAndCutoff.w, 0.01);
    clip(alpha - cutoff);
}
