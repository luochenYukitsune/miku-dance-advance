cbuffer MdaSkyHostConstants : register(b0, space0) {
    float4 MdaSkyBakeFaceAndSize;
    float4 MdaPrimaryLightDirection;
    float4 MdaPrimaryLightColor;
};
SamplerState MdaLinearWrapSampler : register(s0, space2);
SamplerState MdaLinearClampSampler : register(s1, space2);
SamplerState MdaPointWrapSampler : register(s2, space2);
SamplerState MdaPointClampSampler : register(s3, space2);