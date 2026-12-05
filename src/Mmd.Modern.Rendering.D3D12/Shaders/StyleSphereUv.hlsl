float2 MdaGetSphereUv(SurfaceOutput v) {
    float2 defaultUv = float2(.5 * v.SphereProjection.x + .5, -.5 * v.SphereProjection.y + .5);
#ifdef MDA_HAS_SUB_TEXTURE
    return Options.y >= 3 ? v.AdditionalUv : defaultUv;
#else
    return defaultUv;
#endif
}
