// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

struct Triangle { float4 P0; float4 P1; float4 P2; float4 N0U0; float4 N1U1; float4 N2U2; float4 V012; float4 SphereUv01; float4 SphereUv2; uint4 Meta; };
cbuffer FilterConstants:register(b0) { uint4 Dimensions; float4 ViewPixel; };
StructuredBuffer<Triangle> Triangles:register(t0);
StructuredBuffer<float4> Input:register(t1);
Texture2D<float4> Position:register(t2);
Texture2D<float4> Normal:register(t3);
RWStructuredBuffer<float4> Output:register(u0);

bool UnitVector(float3 value,out float3 unit) {
    unit=0;
    if(!all(isfinite(value))) return false;
    float scale=max(abs(value.x),max(abs(value.y),abs(value.z)));
    if(!(scale>0)) return false;
    value/=scale;
    float magnitude=length(value);
    if(!isfinite(magnitude)||!(magnitude>0)) return false;
    unit=value/magnitude; return all(isfinite(unit));
}
bool Guide(int2 pixel,out float3 position,out float3 normal,out float3 face,out uint id,out Triangle tri) {
    position=0;normal=0;face=0;id=0;tri=(Triangle)0;
    float4 p=Position.Load(int3(pixel,0)),n=Normal.Load(int3(pixel,0));
    if(!all(isfinite(p))||!all(isfinite(n))||p.w<0||p.w>1||n.w<1||n.w>Dimensions.z||floor(n.w)!=n.w) return false;
    id=(uint)n.w-1;tri=Triangles[id];
    if(tri.Meta.x>=Dimensions.w||!all(isfinite(tri.P0.xyz))||!all(isfinite(tri.P1.xyz))||!all(isfinite(tri.P2.xyz))) return false;
    float3 a=tri.P1.xyz-tri.P0.xyz,b=tri.P2.xyz-tri.P0.xyz;
    if(!all(isfinite(a))||!all(isfinite(b))) return false;
    float scale=max(max(abs(a.x),max(abs(a.y),abs(a.z))),max(abs(b.x),max(abs(b.y),abs(b.z))));
    if(!(scale>0)||!UnitVector(cross(a/scale,b/scale),face)||!UnitVector(n.xyz,normal)) return false;
    position=p.xyz; return true;
}
bool Connected(Triangle a,Triangle b) {
    return all(a.P0.xyz==b.P0.xyz)||all(a.P0.xyz==b.P1.xyz)||all(a.P0.xyz==b.P2.xyz)
        ||all(a.P1.xyz==b.P0.xyz)||all(a.P1.xyz==b.P1.xyz)||all(a.P1.xyz==b.P2.xyz)
        ||all(a.P2.xyz==b.P0.xyz)||all(a.P2.xyz==b.P1.xyz)||all(a.P2.xyz==b.P2.xyz);
}
float Kernel(int offset) { return offset==0?1:(abs(offset)==1?4.0/6.0:1.0/6.0); }
float BlendFinite(float a,float b,float t) {
    // Same-sign subtraction and opposite-sign weighted addition cannot overflow.
    precise float result=(a>=0)==(b>=0)?a+(b-a)*t:a*(1-t)+b*t;
    return clamp(result,min(a,b),max(a,b));
}
[numthreads(8,8,1)]
void CSMain(uint3 thread:SV_DispatchThreadID) {
    if(any(thread.xy>=Dimensions.xy)) return;
    uint index=thread.y*Dimensions.x+thread.x;
    float4 center=Input[index]; Output[index]=center;
    if(!all(isfinite(center))||!all(isfinite(ViewPixel))||!(ViewPixel.w>0)) return;
    float3 p0,n0,g0;uint id0;Triangle t0;
    if(!Guide(int2(thread.xy),p0,n0,g0,id0,t0)) return;
    float angle=abs(dot(g0,ViewPixel.xyz));
    if(!isfinite(angle)||angle<.2) return;
    float footprint=ViewPixel.w/angle;
    if(!isfinite(footprint)||!(footprint>0)) return;
    float3 mean=center.rgb;float total=1;
    [loop] for(int y=-2;y<=2;y++) [loop] for(int x=-2;x<=2;x++) {
        if(x==0&&y==0) continue;
        int2 pixel=int2(thread.xy)+int2(x,y);
        if(any(pixel<0)||any(pixel>=int2(Dimensions.xy))) continue;
        float3 pi,ni,gi;uint idi;Triangle ti;
        if(!Guide(pixel,pi,ni,gi,idi,ti)||ti.Meta.x!=t0.Meta.x||(idi!=id0&&!Connected(t0,ti))) continue;
        float alignment=saturate(dot(n0,ni));
        if(alignment<.9) continue;
        float3 offset=(pi-p0)/footprint;
        if(!all(isfinite(offset))||length(offset)>4) continue;
        float residual=max(abs(dot(offset,g0)),abs(dot(offset,gi)));
        if(!isfinite(residual)||residual>.15) continue;
        float4 sample=Input[pixel.y*Dimensions.x+pixel.x];
        if(!all(isfinite(sample))) continue;
        float weight=Kernel(x)*Kernel(y)*pow(alignment,32)*exp2(-pow(residual/.05,2));
        if(!isfinite(weight)||!(weight>0)) continue;
        float next=total+weight,t=weight/next;
        mean=float3(BlendFinite(mean.x,sample.x,t),BlendFinite(mean.y,sample.y,t),BlendFinite(mean.z,sample.z,t));
        total=next;
    }
    Output[index]=float4(mean,center.a);
}