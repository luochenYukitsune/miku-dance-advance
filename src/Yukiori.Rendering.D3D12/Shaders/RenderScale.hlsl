Texture2D<float4> InputTexture : register(t0);
SamplerState LinearClamp : register(s0);

struct VSOut {
    float4 Pos : SV_Position;
    float2 Uv  : TEXCOORD0;
};

VSOut VSMain(uint id : SV_VertexID) {
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.Pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    o.Uv = uv;
    return o;
}

float4 PSMain(VSOut i) : SV_Target {
    return InputTexture.SampleLevel(LinearClamp, i.Uv, 0);
}