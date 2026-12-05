Texture2D<float4> InputTexture:register(t0);
cbuffer ExposureConstants:register(b0) { float4 Parameters; };
float4 VSMain(uint id:SV_VertexID):SV_Position {
    float2 uv=float2((id<<1)&2,id&2);return float4(uv*float2(2,-2)+float2(-1,1),0,1);
}
float Decode(float v) { return v<=.04045?v/12.92:pow((v+.055)/1.055,2.4); }
float Encode(float v) { return v<=.0031308?v*12.92:1.055*pow(max(v,0),1/2.4)-.055; }
float4 PSMain(float4 p:SV_Position):SV_Target {
    float4 c=InputTexture.Load(int3(int2(p.xy),0));
    return float4(Encode(Decode(c.r)*Parameters.x),Encode(Decode(c.g)*Parameters.x),Encode(Decode(c.b)*Parameters.x),c.a);
}