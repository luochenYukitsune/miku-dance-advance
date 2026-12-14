struct GiSubTextureUv { float4 Uv01; float4 Uv2; };
StructuredBuffer<GiSubTextureUv> GiSubTextureUvs:register(t10);
float2 GiSubTextureUvAt(uint triangleIndex,float2 bary) {
    GiSubTextureUv row=GiSubTextureUvs[triangleIndex]; float3 w=GiWeights(bary);
    return row.Uv01.xy*w.x+row.Uv01.zw*w.y+row.Uv2.xy*w.z;
}