struct Input {
    float3 Position : POSITION;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
#ifdef MDA_STYLE_GEOM_SUB_TEXTURE_UV
    float4 AdditionalUv : TEXCOORD1;
#endif
#ifdef MDA_STYLE_GEOM_RAW_RADIAL_SEEDS
    float3 RawSeed : RAW_RADIAL;
#endif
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