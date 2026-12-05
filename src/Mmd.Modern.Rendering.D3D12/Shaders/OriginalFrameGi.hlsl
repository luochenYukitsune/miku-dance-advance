cbuffer GiSurfaceConstants:register(b1) {
    uint GiTriangleBase; uint GiSurfaceWidth; float GiSurfaceStrength; float GiOcclusionStrength;
    // xyz is the experimental AO allocation; w: additive 0, continuous palette 1, palette bands 2.
    float4 GiAmbientShare;
};
StructuredBuffer<float4> SurfaceIndirect:register(t3);
Texture2D<float4> SurfaceGiPosition:register(t4);
Texture2D<float4> SurfaceGiNormal:register(t5);
struct GiGBufferOutput { float4 WorldDepth:SV_Target0; float4 NormalId:SV_Target1; };
GiGBufferOutput PSGBuffer(SurfaceOutput v,uint primitive:SV_PrimitiveID) {
    float4 texel=DiffuseMap.Sample(SelectedSampler,v.Uv);
    float4 sphere=Options.y>0?SphereMap.Sample(SelectedSampler,float2(.5*v.SphereProjection.x+.5,-.5*v.SphereProjection.y+.5)):float4(1,1,1,1);
    float alpha=EgColor.a*texel.a*sphere.a;
    clip(alpha-Options.x);clip(alpha-.999);
    GiGBufferOutput o;o.WorldDepth=float4(v.WorldPosition,v.Position.z);
    o.NormalId=float4(normalize(v.Normal),(float)(GiTriangleBase+primitive+1));return o;
}
float3 GiOccludableFill(SurfaceOutput v) {
    float3 texel=DiffuseMap.Sample(SelectedSampler,v.Uv).rgb;
    precise float3 fill=EgColor.rgb*GiAmbientShare.rgb*texel;
    if(Options.y==1) fill=fill*SphereMap.Sample(SelectedSampler,float2(.5*v.SphereProjection.x+.5,-.5*v.SphereProjection.y+.5)).rgb;
    float3 q=v.LightClip.xyz/v.LightClip.w; float2 uv=float2(.5+.5*q.x,.5-.5*q.y);
    if(uv.x<0||uv.x>1||uv.y<0||uv.y>1) return fill;
    precise float delta=max(q.z-ShadowMap.Sample(ShadowSampler,uv),0);
    precise float weighted=delta*(ShadowOptions.y>0?8000:1500);
    if(ShadowOptions.y>0) weighted=weighted*uv.y;
    precise float visibility=1-saturate(weighted-.3);
    float c=min(saturate(dot(normalize(v.Normal),IncomingLight.xyz)*3),visibility);
    if(Options.z>0) return fill*(c+ToonShadowColor.rgb*(1-c));
    return fill*c+fill*ToonShadowColor.rgb*(1-c);
}
bool GiToonPaletteDelta(SurfaceOutput v,float3 incident,out float3 increment) {
    increment=0;
    if(GiSurfaceStrength==0 || all(incident==0)) return false;
    float3 q=v.LightClip.xyz/v.LightClip.w; float2 uv=float2(.5+.5*q.x,.5-.5*q.y);
    if(uv.x<0||uv.x>1||uv.y<0||uv.y>1) return false;
    precise float delta=max(q.z-ShadowMap.Sample(ShadowSampler,uv),0);
    precise float weighted=delta*(ShadowOptions.y>0?8000:1500);
    if(ShadowOptions.y>0) weighted=weighted*uv.y;
    precise float visibility=1-saturate(weighted-.3);
    float c=min(saturate(dot(normalize(v.Normal),IncomingLight.xyz)*3),visibility);
    if(c==1) return false;
    precise float3 toonFactor=c+ToonShadowColor.rgb*(1-c);
    precise float3 diffuseLit=EgColor.rgb*DiffuseMap.Sample(SelectedSampler,v.Uv).rgb;
    if(Options.y==1) diffuseLit=diffuseLit*SphereMap.Sample(SelectedSampler,float2(.5*v.SphereProjection.x+.5,-.5*v.SphereProjection.y+.5)).rgb;
    // ReferenceRadiance is fixed at 1 in the current linear-UNorm numerical convention.
    // Add sphere and specular retain their original contributions outside this budget.
    if(GiAmbientShare.w==2) {
        // A shared neutral scalar follows the original palette direction. Five fixed
        // fill levels consume at most 25% of its dark-to-lit contrast; texture RGB is untouched.
        float luminance=dot(max(incident,0),float3(.2126,.7152,.0722));
        float mapped=saturate(GiSurfaceStrength*luminance/1.0);
        float fill=floor(mapped*4+.5)*.0625;
        increment=diffuseLit*max(1-toonFactor,0)*fill;
        return any(increment!=0);
    }
    increment=diffuseLit*max(1-toonFactor,0)*saturate(GiSurfaceStrength*max(incident,0)/1.0);
    return any(increment!=0);
}
float4 PSSurfaceGi(SurfaceOutput v,uint primitive:SV_PrimitiveID):SV_Target {
    float4 color=PSSurface(v);
    int3 pixel=int3((int2)v.Position.xy,0);
    float4 receiver=SurfaceGiNormal.Load(pixel);
    float depth=SurfaceGiPosition.Load(pixel).w;
    if(color.a>=.999 && receiver.w==(float)(GiTriangleBase+primitive+1) && depth==v.Position.z) {
        float4 transport=SurfaceIndirect[pixel.y*GiSurfaceWidth+pixel.x];
        if(GiOcclusionStrength>0) color.rgb-=GiOccludableFill(v)*((1-transport.a)*GiOcclusionStrength);
        if(GiAmbientShare.w>=1) {
            float3 increment;
            if(!GiToonPaletteDelta(v,transport.rgb,increment)) return color;
            color.rgb+=increment;return color;
        }
        color.rgb+=transport.rgb*GiSurfaceStrength;
    }
    return color;
}