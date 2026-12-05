cbuffer GiSurfaceConstants : register(b1) {
    uint GiTriangleBase; uint GiSurfaceWidth; float GiSurfaceStrength; float GiOcclusionStrength;
    float4 GiAmbientShare;
};
StructuredBuffer<float4> SurfaceIndirect : register(t3);
Texture2D<float4> SurfaceGiPosition : register(t4);
Texture2D<float4> SurfaceGiNormal : register(t5);