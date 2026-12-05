cbuffer FsrConstants : register(b0) { float4 Extents; float4 Sharpness; };
Texture2D<float4> InputTexture : register(t0);
SamplerState LinearClamp : register(s0);
AF4 FsrEasuRF(AF2 p) { return InputTexture.GatherRed(LinearClamp, p); }
AF4 FsrEasuGF(AF2 p) { return InputTexture.GatherGreen(LinearClamp, p); }
AF4 FsrEasuBF(AF2 p) { return InputTexture.GatherBlue(LinearClamp, p); }
AF4 FsrRcasLoadF(ASU2 p) {
    // Texture.Load does not obey sampler addressing. Clamp all five taps, including one-pixel axes.
    return InputTexture.Load(int3(clamp(p, int2(0, 0), int2(Extents.zw) - 1), 0));
}
void FsrRcasInputF(inout AF1 r, inout AF1 g, inout AF1 b) {}
float4 VSMain(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
float4 PSEasu(float4 position : SV_Position) : SV_Target {
    uint4 c0, c1, c2, c3;
    FsrEasuCon(c0, c1, c2, c3, Extents.x, Extents.y, Extents.x, Extents.y, Extents.z, Extents.w);
    float3 color; FsrEasuF(color, uint2(position.xy), c0, c1, c2, c3);
    return float4(color, 1);
}
float4 PSRcas(float4 position : SV_Position) : SV_Target {
    uint4 con; FsrRcasCon(con, Sharpness.x);
    float3 color; FsrRcasF(color.r, color.g, color.b, uint2(position.xy), con);
    return float4(color, 1);
}