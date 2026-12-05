float3 WutheringBoundedSpecular(float3 n, float3 h) {
    float authoredLobe = pow(max(0, dot(n, h)), SpecularPower.w);
    float highlightBand = authoredLobe * smoothstep(.10, .30, authoredLobe * authoredLobe);
    return saturate(authoredLobe * SpecularPower.rgb) * highlightBand;
}