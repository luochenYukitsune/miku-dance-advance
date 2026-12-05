float3 PtDiffuseTexel(uint matIndex, GiTriangle tri, float2 bary) {
    GiMaterial m = GiMaterials[matIndex];
    return PtSampleTexture(m.DiffuseTexture, PtDiffuseUv(tri, bary), m.DiffuseTexture.w).rgb;
}