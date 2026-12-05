cbuffer ResolveConstants : register(b0) { float4 Info; };
Texture2DMS<float> MsaaDepth : register(t0);
float4 VSMain(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
float PSResolveDepth(float4 pos : SV_Position) : SV_Target {
    int2 coord = clamp(int2(pos.xy), int2(0, 0), max(int2(Info.yz) - 1, int2(0, 0)));
    int count = max((int)Info.x, 1);
    float minDepth = 1.0;
    [loop] for (int s = 0; s < count; s++) {
        minDepth = min(minDepth, MsaaDepth.Load(coord, s));
    }
    return minDepth;
}