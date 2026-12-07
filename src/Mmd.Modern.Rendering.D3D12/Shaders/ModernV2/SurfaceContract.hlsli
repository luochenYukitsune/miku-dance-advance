#ifndef MDA_MODERN_V2_SURFACE_CONTRACT_HLSLI
#define MDA_MODERN_V2_SURFACE_CONTRACT_HLSLI

#include "ShaderInterop.hlsli"

// V2 Surface & Outline plugin shader ABI contract.
// Built-in Modern V2 passes and V2 Style Plugins share these exact structs via #include "ModernV2/SurfaceContract.hlsli".

struct MdaV2SurfaceInput
{
    float3 WorldPosition;
    float3 WorldNormal;
    float3 SmoothNormal;
    float3 ViewDir;
    float2 Uv;
    float2 AdditionalUv;
    float2 ScreenUv;
    float4 VertexColor;
    float  ClipW;
    bool   IsFrontFace;
    uint   SemanticRole;
    uint   SemanticFlags;
    uint   MaterialFlags;
};

struct MdaV2SurfaceOutput
{
    float3 ColorLinear;
    float  Alpha;
    float3 ShadingNormal;
    float  Roughness;
    float  ReactiveMask;
    float  AoWeight;
    uint   SemanticRole;
    uint   SemanticFlags;
};

struct MdaV2OutlineInput
{
    float3 WorldPosition;
    float3 WorldNormal;
    float2 Uv;
    float4 VertexColor;
    uint   SemanticRole;
};

MdaV2SurfaceOutput MdaV2CreateDefaultSurfaceOutput(MdaV2SurfaceInput input)
{
    MdaV2SurfaceOutput o;
    o.ColorLinear = float3(0.0, 0.0, 0.0);
    o.Alpha = 1.0;
    o.ShadingNormal = dot(input.WorldNormal, input.WorldNormal) > 1e-12 ? normalize(input.WorldNormal) : float3(0.0, 1.0, 0.0);
    o.Roughness = 0.7;
    o.ReactiveMask = 0.0;
    o.AoWeight = 1.0;
    o.SemanticRole = input.SemanticRole;
    o.SemanticFlags = input.SemanticFlags;
    return o;
}

// Helper for V2 Style Plugins to read their custom per-material ByteAddressBuffer constant payload (16-byte aligned).
float4 MdaV2LoadPluginFloat4(DrawConstantsData drawData, uint byteOffset)
{
    if (drawData.PluginBufferMeta.x == MDA_INVALID_RESOURCE || byteOffset + 16u > drawData.PluginBufferMeta.y)
        return float4(0.0, 0.0, 0.0, 0.0);
    return asfloat(g_RawBuf[NonUniformResourceIndex(drawData.PluginBufferMeta.x)].Load4(byteOffset));
}

// Helper for V2 Style Plugins to sample their bound Texture2D slot [0..7] with optional fallback color.
float4 MdaV2SamplePluginTex2D(DrawConstantsData drawData, uint slotIndex, uint samplerIdx, float2 uv, float4 fallbackColor)
{
    uint texIdx = MDA_INVALID_RESOURCE;
    if (slotIndex == 0u) texIdx = drawData.PluginTexIndices0.x;
    else if (slotIndex == 1u) texIdx = drawData.PluginTexIndices0.y;
    else if (slotIndex == 2u) texIdx = drawData.PluginTexIndices0.z;
    else if (slotIndex == 3u) texIdx = drawData.PluginTexIndices0.w;
    else if (slotIndex == 4u) texIdx = drawData.PluginTexIndices1.x;
    else if (slotIndex == 5u) texIdx = drawData.PluginTexIndices1.y;
    else if (slotIndex == 6u) texIdx = drawData.PluginTexIndices1.z;
    else if (slotIndex == 7u) texIdx = drawData.PluginTexIndices1.w;

    if (texIdx == MDA_INVALID_RESOURCE)
        return fallbackColor;
    return SampleBindless2D(texIdx, samplerIdx, uv);
}

#endif
