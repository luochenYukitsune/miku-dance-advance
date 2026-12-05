float3 PtDiffuseTexel(uint matIndex, GiTriangle tri, float2 bary) {
    GiMaterial m = GiMaterials[matIndex];
    PtDiffuseTextureFactor factor = PtDiffuseFactors[matIndex];
    float3 raw = PtSampleTexture(m.DiffuseTexture, PtDiffuseUv(tri, bary), m.DiffuseTexture.w).rgb;
    precise float weight = factor.Multiply.w + factor.Add.w;
    precise float3 effective = (raw * factor.Multiply.rgb + factor.Add.rgb) * weight + (1.0 - weight);
    return effective;
}