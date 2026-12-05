cbuffer DiffusionConstants : register(b0) { float4 Parameters; };
Texture2D<float4> Original : register(t0);
Texture2D<float4> Horizontal : register(t1);
SamplerState LinearClamp : register(s0);
float4 VSMain(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
float Weight(int tap) {
    float x = (float)tap / 3.5;
    return exp(-.5 * x * x);
}
float4 PSHorizontal(float4 position : SV_Position) : SV_Target {
    float2 uv = position.xy / Parameters.xy;
    float stepX = Parameters.w * Parameters.y / Parameters.x;
    float3 sum = 0; float total = 0;
    [unroll] for (int i = -7; i <= 7; i++) {
        float w = Weight(i);
        float3 sampled = Original.SampleLevel(LinearClamp, uv + float2(i * stepX, 0), 0).rgb;
        sum += sampled * sampled * w; total += w;
    }
    return float4(sum / total, 1);
}
float4 PSComposite(float4 position : SV_Position) : SV_Target {
    float2 uv = position.xy / Parameters.xy;
    float3 sum = 0; float total = 0;
    [unroll] for (int i = -7; i <= 7; i++) {
        float w = Weight(i);
        sum += Horizontal.SampleLevel(LinearClamp, uv + float2(0, i * Parameters.w), 0).rgb * w;
        total += w;
    }
    float3 original = Original.SampleLevel(LinearClamp, uv, 0).rgb;
    float3 squared = original * original;
    float3 blurred = sum / total;
    float3 screen = blurred + squared - blurred * squared;
    if (dot(squared, float3(.29, .59, .12)) > dot(screen, float3(.29, .59, .12))) screen = squared;
    return float4(lerp(original, screen, Parameters.z), 1);
}