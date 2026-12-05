float3 BloomStraight(float4 premultiplied) {
    return premultiplied.a > 0 ? saturate(premultiplied.rgb / premultiplied.a) : 0;
}
float3 SamplePrefilterTapAlpha(float2 uv) {
    float4 s = Source0.SampleLevel(LinearClamp, uv, 0);
    return BloomStraight(s) * s.a;
}
float4 PSPrefilterAlpha(VSOut input) : SV_Target {
    float2 uv = input.Uv;
    float2 d = TexelSize.xy * 0.5;
    float3 c0 = SamplePrefilterTapAlpha(uv + float2(-d.x, -d.y));
    float3 c1 = SamplePrefilterTapAlpha(uv + float2( d.x, -d.y));
    float3 c2 = SamplePrefilterTapAlpha(uv + float2(-d.x,  d.y));
    float3 c3 = SamplePrefilterTapAlpha(uv + float2( d.x,  d.y));
    float3 avg = (c0 + c1 + c2 + c3) * 0.25;
    return float4(ExtractBright(avg), 1.0);
}
float4 PSCompositeAlpha(VSOut input) : SV_Target {
    float4 center = Source0.Load(int3(int2(input.Position.xy), 0));
    if (center.a <= 0) return 0;
    float3 original = BloomStraight(center);
    float3 bloom = max(Source1.SampleLevel(LinearClamp, input.Uv, 0).rgb, 0);
    float3 result = CompositeBloom(original, bloom);
    return float4(result * center.a, center.a);
}