float4 PSBakeProceduralSky(float4 pos : SV_Position, float2 texcoord : TEXCOORD0) : SV_Target {
    float3 d = CubeFaceDirection((int)MdaSkyBakeFaceAndSize.x, texcoord);
    float3 col = max(MdaSampleProceduralSky(d), 0.0);
    return float4(col, 1.0);
}