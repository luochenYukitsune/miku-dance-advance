float2 PtSubTextureUvAt(uint triangleIndex, float2 bary) {
    PtSubTextureUv row = PtSubTextureUvs[triangleIndex];
    float3 w = PtWeights(bary);
    return row.Uv01.xy * w.x + row.Uv01.zw * w.y + row.Uv2.xy * w.z;
}