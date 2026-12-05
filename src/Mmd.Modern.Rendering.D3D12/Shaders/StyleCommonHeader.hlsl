cbuffer FrameConstants : register(b0) {
    row_major float4x4 World;
    row_major float4x4 NormalWorld;
    row_major float4x4 ViewProjection;
    row_major float4x4 SphereRotation;
    row_major float4x4 LightViewProjection;
    float4 EgColor;
    float4 SpecularPower;
    float4 IncomingLight;
    float4 EyePosition;
    float4 ToonShadowColor;
    float4 Options;
    float4 ShadowOptions;
    float4 GroundDirection;
    float4 PmxMaterialTreatmentParams;
    float4 StylizedShadeParams;
    float4 StylizedTintParams;
    float4 StylizedWarmParams;
    float4 StylizedGradeParams;
    float4 MdaExtraSurfaceParams;
    float4 StylizedExtraParams;
    float4 StylizedFaceLightDir;
};
Texture2D<float4> DiffuseMap : register(t0);
Texture2D<float4> SphereMap : register(t1);
Texture2D<float> ShadowMap : register(t2);
SamplerState SelectedSampler : register(s0);
SamplerState ShadowSampler : register(s1);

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