float StarRailLightResponse(float nDotL, float visibility) {
    float halfLambert = saturate(nDotL * .5 + .5);
    float band;
    if (IncomingLight.w <= 0) band = halfLambert >= ShadowOptions.w ? 1 : 0;
    else {
        float lower = ShadowOptions.w - IncomingLight.w;
        band = saturate((halfLambert - lower) / IncomingLight.w);
    }
    if (EyePosition.w < 1) band = lerp(1, band, EyePosition.w);
    if (GroundDirection.w < 1) visibility = lerp(1, visibility, GroundDirection.w);
    return band * visibility;
}