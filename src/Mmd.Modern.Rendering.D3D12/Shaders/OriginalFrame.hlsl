cbuffer FrameConstants:register(b0) {
    row_major float4x4 World; row_major float4x4 NormalWorld;
    row_major float4x4 ViewProjection; row_major float4x4 SphereRotation;
    row_major float4x4 LightViewProjection;
    float4 EgColor; float4 SpecularPower; float4 IncomingLight; float4 EyePosition;
    float4 ToonShadowColor; float4 Options; float4 ShadowOptions; float4 GroundDirection;
};
Texture2D<float4> DiffuseMap:register(t0); Texture2D<float4> SphereMap:register(t1);
Texture2D<float> ShadowMap:register(t2);
SamplerState SelectedSampler:register(s0); SamplerState ShadowSampler:register(s1);
struct Input { float3 Position:POSITION; float3 Normal:NORMAL; float2 Uv:TEXCOORD0; };
struct SurfaceOutput {
    float4 Position:SV_POSITION; float3 Normal:NORMAL; float2 Uv:TEXCOORD0;
    float3 WorldPosition:TEXCOORD1; float2 SphereProjection:TEXCOORD2; float4 LightClip:TEXCOORD3;
};
SurfaceOutput VSSurface(Input v) {
    SurfaceOutput o; float4 p=mul(float4(v.Position,1),World);
    o.Position=mul(p,ViewProjection); o.WorldPosition=p.xyz; o.Normal=mul(float4(v.Normal,0),NormalWorld).xyz;
    o.Uv=v.Uv; o.SphereProjection=mul(float4(v.Normal,0),SphereRotation).xy;
    o.LightClip=ShadowOptions.z>0?mul(float4(v.Position,1),LightViewProjection):float4(0,0,0,1); return o;
}
float4 PSSurface(SurfaceOutput v):SV_Target {
    float4 texel=DiffuseMap.Sample(SelectedSampler,v.Uv);
    float4 sphere=Options.y>0?SphereMap.Sample(SelectedSampler,float2(.5*v.SphereProjection.x+.5,-.5*v.SphereProjection.y+.5)):float4(1,1,1,1);
    float alpha=EgColor.a*texel.a*sphere.a;
    precise float3 baseColor=EgColor.rgb*texel.rgb;
    if(Options.y==1) baseColor=baseColor*sphere.rgb; if(Options.y==2) baseColor=baseColor+sphere.rgb;
    float3 n=normalize(v.Normal); float3 l=IncomingLight.xyz;
    float3 h=normalize(l+normalize(EyePosition.xyz-v.WorldPosition));
    float3 highlight=saturate(pow(max(0,dot(n,h)),SpecularPower.w)*SpecularPower.rgb);
    float3 q=v.LightClip.xyz/v.LightClip.w; float2 uv=float2(.5+.5*q.x,.5-.5*q.y);
    if(uv.x<0||uv.x>1||uv.y<0||uv.y>1) { clip(alpha-Options.x); return float4(baseColor+highlight,alpha); }
    precise float delta=max(q.z-ShadowMap.Sample(ShadowSampler,uv),0);
    precise float weighted=delta*(ShadowOptions.y>0?8000:1500);
    if(ShadowOptions.y>0) weighted=weighted*uv.y;
    precise float visibility=1-saturate(weighted-.3);
    float c=min(saturate(dot(n,l)*3),visibility);
    precise float3 color;
    if(Options.z>0) color=baseColor*(c+ToonShadowColor.rgb*(1-c))+highlight*c;
    else color=baseColor*c+baseColor*ToonShadowColor.rgb*(1-c)+highlight*c;
    if(Options.w>0) alpha=.5; clip(alpha-Options.x); return float4(color,alpha);
}
struct DepthOutput { float4 Position:SV_POSITION; float4 LightClip:TEXCOORD0; };
DepthOutput VSDepth(float3 position:POSITION) { DepthOutput o; o.Position=mul(float4(position,1),LightViewProjection); o.LightClip=o.Position; return o; }
float4 PSDepth(DepthOutput v):SV_Target { return float4(v.LightClip.z/v.LightClip.w,0,0,1); }
float4 VSGround(float3 position:POSITION):SV_POSITION {
    float4 p=float4(position.x-position.y*GroundDirection.x/GroundDirection.y,.1,position.z-position.y*GroundDirection.z/GroundDirection.y,1);
    return mul(mul(p,World),ViewProjection);
}
float4 PSColor():SV_Target { return EgColor; }