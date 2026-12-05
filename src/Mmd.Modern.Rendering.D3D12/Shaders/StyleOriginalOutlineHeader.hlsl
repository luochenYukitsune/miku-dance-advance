cbuffer OutlineConstants : register(b0) {
    row_major float4x4 WorldViewProjection;
    float4 Color;
    float4 WidthScale;
};
SamplerState MdaLinearWrapSampler : register(s0, space2);
SamplerState MdaLinearClampSampler : register(s1, space2);
SamplerState MdaPointWrapSampler : register(s2, space2);
SamplerState MdaPointClampSampler : register(s3, space2);
struct MdaTangentCorner {
    float4 WorldPosition;
    float4 WorldNormal;
    float4 Tangent;
    float4 UvParity;
};
struct MdaOutlineVertexInput {
    float3 OriginalPosition;
    float3 Normal;
    float2 Uv;
    float2 AdditionalUv;
    float4 WidthSource;
};
struct SurfaceOutput {
    float4 Position : SV_POSITION;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    float3 WorldPosition : TEXCOORD1;
    float2 SphereProjection : TEXCOORD2;
    float4 LightClip : TEXCOORD3;
#ifdef MDA_STYLE_GEOM_SUB_TEXTURE_UV
    float2 AdditionalUv : TEXCOORD4;
#endif
#ifdef MDA_STYLE_GEOM_RAW_RADIAL_SEEDS
    float3 RawSeed : TEXCOORD5;
#endif
#ifdef MDA_STYLE_GEOM_MODEL_POSITION
    float3 ModelPosition : TEXCOORD6;
#endif
#ifdef MDA_STYLE_GEOM_MODEL_NORMAL
    float3 ModelNormal : TEXCOORD7;
#endif
#ifdef MDA_STYLE_HOOK_VERTEX_CUSTOM_DATA
    float4 MdaCustom0 : TEXCOORD8;
    float4 MdaCustom1 : TEXCOORD9;
#endif
};