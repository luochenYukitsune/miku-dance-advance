cbuffer CharacterOutlineConstants : register(b4) {
    row_major float4x4 OutlineWorldViewProjection;
    float4 CharacterOutlineColor;
    float4 CharacterOutlineOptions;
};
struct CharacterOutlineInput {
    float3 Expanded : POSITION0;
    float3 Position : POSITION1;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    float2 AdditionalUv : TEXCOORD1;
    float4 WidthSource : TEXCOORD2;
};
struct MdaOutlineVertexInput {
    float3 OriginalPosition;
    float3 Normal;
    float2 Uv;
    float2 AdditionalUv;
    float4 WidthSource;
};