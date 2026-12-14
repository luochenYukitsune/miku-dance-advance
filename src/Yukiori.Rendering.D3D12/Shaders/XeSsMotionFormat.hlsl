Texture2D<float2> Motion : register(t0);
float4 VS(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2); return float4(uv * float2(2,-2) + float2(-1,1),0,1);
}
float2 PS(float4 pos : SV_Position) : SV_Target { return Motion.Load(int3(pos.xy,0)); }