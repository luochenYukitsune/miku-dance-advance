Texture2D<float4> InputTexture : register(t0);
cbuffer ToneCurveConstants : register(b0) {
    float4 CurveParams;    // contrast, shoulder, saturation, 0
    float4 ShadowTint;     // rgb, 0
    float4 HighlightTint;  // rgb, 0
};
float4 VSMain(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
float ApplyCurve(float x, float contrast, float shoulder) {
    x = saturate(x);
    if (contrast != 0) {
        float s = x * x * (3.0 - 2.0 * x);
        x = saturate(lerp(x, s, contrast));
    }
    if (shoulder > 0) {
        // Soft highlight shoulder compresses near-white peaks monotonically without lifting values above knee.
        float knee = 0.68;
        if (x > knee) {
            float t = (x - knee) / (1.0 - knee);
            float compressed = knee + (1.0 - knee) * (t / (1.0 + shoulder * t));
            x = saturate(compressed);
        }
    }
    return x;
}
float4 PSMain(float4 p : SV_Position) : SV_Target {
    float4 c = InputTexture.Load(int3(int2(p.xy), 0));
    if (c.a <= 0) return c;
    float3 rgb = c.rgb;
    float peak = max(rgb.r, max(rgb.g, rgb.b));
    if (peak > 0) {
        float3 pigment = rgb / peak;
        float luma = dot(rgb, float3(0.2126, 0.7152, 0.0722));
        if (CurveParams.z != 1.0) {
            float chroma = 1.0 - min(pigment.r, min(pigment.g, pigment.b));
            if (chroma > 0)
                pigment = 1.0 + (pigment - 1.0) * min(CurveParams.z, 1.0 / chroma);
        }
        float curvedPeak = ApplyCurve(peak, CurveParams.x, CurveParams.y);
        rgb = pigment * curvedPeak;
        float3 split = lerp(ShadowTint.rgb, HighlightTint.rgb, smoothstep(0.15, 0.85, luma));
        rgb = saturate(rgb * split);
    }
    return float4(rgb, c.a);
}