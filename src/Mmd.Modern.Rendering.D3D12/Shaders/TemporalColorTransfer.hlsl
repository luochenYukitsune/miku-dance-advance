Texture2D<float4> InputTexture : register(t0);
float4 VSMain(uint id : SV_VertexID) : SV_Position {
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}
float Decode(float value) {
    return value <= 0.04045 ? value / 12.92 : pow((value + 0.055) / 1.055, 2.4);
}
float Encode(float value) {
    return value <= 0.0031308 ? value * 12.92 : 1.055 * pow(max(value, 0.0), 1.0 / 2.4) - 0.055;
}
float4 PSDecode(float4 position : SV_Position) : SV_Target {
    float4 color = InputTexture.Load(int3(int2(position.xy), 0));
    return float4(Decode(color.r), Decode(color.g), Decode(color.b), color.a);
}
float4 PSEncode(float4 position : SV_Position) : SV_Target {
    float4 color = InputTexture.Load(int3(int2(position.xy), 0));
    return float4(Encode(color.r), Encode(color.g), Encode(color.b), color.a);
}