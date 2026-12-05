float4 PSMainAlpha(VSOut input) : SV_Target {
    int2 maxCoord = max(int2(Metrics.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);
    float4 center = ColorTexture.Load(int3(coord, 0));
    if (center.a <= 0.0) return float4(0, 0, 0, 0);
    float centerDepth = DepthTexture.Load(int3(coord, 0));
    if (centerDepth >= 0.999999) return center;
    float3 straight = saturate(center.rgb / center.a);
    float rim = ComputeRimMask(coord, (float2(coord) + 0.5) * Metrics.zw, centerDepth);
    float3 result = ApplyRimColor(straight, rim);
    return float4(result * center.a, center.a);
}