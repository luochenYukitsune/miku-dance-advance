float EndfieldLightResponseCore(float nDotL, float visibility) {
    float halfLambert = saturate(nDotL * .5 + .5);
    float band;
    if (IncomingLight.w <= 0) band = halfLambert >= ShadowOptions.w ? 1 : 0;
    else {
        float lowerThreshold = ShadowOptions.w - IncomingLight.w;
        float upperThreshold = ShadowOptions.w + IncomingLight.w;
        float halfTransition = IncomingLight.w * .25;
        float lowerBand = smoothstep(lowerThreshold - halfTransition, lowerThreshold + halfTransition, halfLambert);
        float upperBand = smoothstep(upperThreshold - halfTransition, upperThreshold + halfTransition, halfLambert);
        band = .5 * lowerBand + .5 * upperBand;
    }
    if (EyePosition.w < 1) band = lerp(1, band, EyePosition.w);
    if (GroundDirection.w < 1) visibility = lerp(1, visibility, GroundDirection.w);
    return band * visibility;
}