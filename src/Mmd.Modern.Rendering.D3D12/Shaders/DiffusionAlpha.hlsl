float3 StraightDisplay(float4 premultiplied) {
    return premultiplied.a > 0 ? saturate(premultiplied.rgb / premultiplied.a) : 0;
}
float4 PSHorizontalAlpha(float4 position : SV_Position) : SV_Target {
    float2 uv = position.xy / Parameters.xy;
    float stepX = Parameters.w * Parameters.y / Parameters.x;
    float4 sum = 0; float total = 0;
    [unroll] for (int i = -7; i <= 7; i++) {
        float w = Weight(i);
        float4 sampled = Original.SampleLevel(LinearClamp, uv + float2(i * stepX, 0), 0);
        float3 straight = StraightDisplay(sampled);
        sum += float4(sampled.a * straight * straight, sampled.a) * w;
        total += w;
    }
    return sum / total;
}
float4 PSCompositeAlpha(float4 position : SV_Position) : SV_Target {
    float4 center = Original.Load(int3(int2(position.xy), 0));
    if (center.a <= 0) return 0;
    float2 uv = position.xy / Parameters.xy;
    float4 sum = 0;
    [unroll] for (int i = -7; i <= 7; i++)
        sum += Horizontal.SampleLevel(LinearClamp, uv + float2(0, i * Parameters.w), 0) * Weight(i);
    float3 original = StraightDisplay(center);
    float3 squared = original * original;
    float3 blurred = sum.a > 0 ? sum.rgb / sum.a : squared;
    float3 screen = blurred + squared - blurred * squared;
    if (dot(squared, float3(.29, .59, .12)) > dot(screen, float3(.29, .59, .12))) screen = squared;
    return float4(lerp(original, screen, Parameters.z) * center.a, center.a);
}