struct MdaPostProcessVSOut {
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};
MdaPostProcessVSOut VSMain(uint id : SV_VertexID) {
    MdaPostProcessVSOut o;
    o.Uv = float2((id << 1) & 2, id & 2);
    o.Position = float4(o.Uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}