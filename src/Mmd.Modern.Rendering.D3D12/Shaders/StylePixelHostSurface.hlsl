float4 MdaPSSurface(SurfaceOutput v) {
#ifdef MDA_STYLE_ALLOW_STYLIZED_WRAPPER
    float4 color = MdaPSSurfaceStylized(v);
#else
    float4 color = MdaPSSurfaceCore(v);
#endif
#ifdef MDA_STYLE_HOOK_PRIMARY_SURFACE_POST
    color = MdaStylePrimarySurfacePost(v, color);
#endif
    return color;
}