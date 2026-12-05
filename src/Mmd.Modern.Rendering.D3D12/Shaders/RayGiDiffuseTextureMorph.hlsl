struct GiDiffuseTextureFactor { float4 Multiply; float4 Add; };
StructuredBuffer<GiDiffuseTextureFactor> GiDiffuseTextureFactors:register(t8);
float3 GetAlbedo(uint triangleIndex,float2 bary) {
    GiTriangle tri=GiTriangles[triangleIndex]; GiMaterial material=GiMaterials[tri.Meta.x];
    GiDiffuseTextureFactor factor=GiDiffuseTextureFactors[tri.Meta.x];
    float3 raw=SampleTexture(material.DiffuseTexture,GiDiffuseUv(tri,bary),material.DiffuseTexture.w).rgb;
    precise float weight=factor.Multiply.w+factor.Add.w;
    precise float3 scaled=raw*factor.Multiply.rgb;
    precise float3 biased=scaled+factor.Add.rgb;
    precise float3 weighted=biased*weight;
    precise float3 effective=weighted+(1-weight);
    return saturate(material.DiffuseFactor.rgb*effective);
}