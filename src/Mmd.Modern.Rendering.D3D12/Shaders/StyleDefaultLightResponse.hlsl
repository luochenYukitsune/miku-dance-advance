float MdaStyleLightResponse(SurfaceOutput v, float3 n, float3 l, float visibility) {
    return MdaLightResponseDefault(v, n, l, visibility);
}