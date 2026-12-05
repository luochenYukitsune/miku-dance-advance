float3 StarRailAuthoredSpecular(float3 n, float3 h) {
    float authoredLobe = pow(max(0, dot(n, h)), SpecularPower.w);
    float highlightBand = smoothstep(.45, .55, authoredLobe);
    return saturate(authoredLobe * SpecularPower.rgb) * highlightBand;
}