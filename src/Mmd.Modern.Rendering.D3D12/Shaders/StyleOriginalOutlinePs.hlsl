float4 PSOriginalOutline(SurfaceOutput v) : SV_Target {
    float4 outlineColor = Color;
#ifdef MDA_STYLE_HOOK_OUTLINE_COLOR
    outlineColor = MdaStyleOutlineColor(v, outlineColor);
#endif
    return outlineColor;
}