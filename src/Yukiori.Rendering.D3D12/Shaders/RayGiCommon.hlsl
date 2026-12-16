// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

struct GiTriangle { float4 P0; float4 P1; float4 P2; float4 N0U0; float4 N1U1; float4 N2U2; float4 V012; float4 SphereUv01; float4 SphereUv2; uint4 Meta; };
struct GiMaterial { float4 DiffuseFactor; float4 Emission; uint4 DiffuseTexture; uint4 SphereTexture; float4 Parameters; uint4 Flags; };
struct GiBvhNode { float4 BoundsMin; float4 BoundsMax; uint4 Data; };
struct GiRay { float3 Origin; float TMin; float3 Direction; float TMax; };
struct GiHit { uint TriangleIndex; float T; float2 Barycentrics; uint FrontFace; };
cbuffer GiConstants:register(b0) {
    uint4 GiDispatch; uint4 GiCounts; float4 GiLightDirectionDistance;
    float4 GiIrradianceStrength; float4 GiTuning; float4 GiReserved;
    row_major float4x4 GiCamera;
};
StructuredBuffer<GiTriangle> GiTriangles:register(t0);
StructuredBuffer<GiMaterial> GiMaterials:register(t1);
StructuredBuffer<uint> GiTexels:register(t2);
StructuredBuffer<GiBvhNode> GiBvhNodes:register(t3);
StructuredBuffer<uint> GiTriangleOrder:register(t4);
Texture2D<float4> GiGBufferPosition:register(t5);
Texture2D<float4> GiGBufferNormal:register(t6);
#ifdef GI_HARDWARE
RaytracingAccelerationStructure GiHardwareScene:register(t7);
#endif
RWStructuredBuffer<float4> GiIndirect:register(u0);
RWStructuredBuffer<uint> GiDiagnostics:register(u1);
#ifdef GI_SKY_ENV
cbuffer GiSkyConstants:register(b0,space2) {
    float4 GiSkyTintIntensity;
    float4 GiSkyParams;
};
TextureCube<float4> GiSkyRadianceCube:register(t0,space2);
StructuredBuffer<uint> GiSkyMaterialFlags:register(t1,space2);
SamplerState GiSkySampler:register(s0,space2);
float3 GiSampleSky(float3 dir) {
    float s=sin(GiSkyParams.x),c=cos(GiSkyParams.x);
    float3 d=float3(dir.x*c-dir.z*s,dir.y,dir.x*s+dir.z*c);
    return max(GiSkyRadianceCube.SampleLevel(GiSkySampler,normalize(d),0).rgb,0.0)*GiSkyTintIntensity.rgb*GiSkyTintIntensity.w;
}
bool GiMaterialAllowsSky(uint materialIndex) {
    return (GiSkyMaterialFlags[materialIndex]&1u)!=0u;
}
#endif
void ReportTraversalOverflow() { InterlockedAdd(GiDiagnostics[0],1); }
void ReportSecondaryHit() {
    #ifdef GI_DIAGNOSTICS
    InterlockedAdd(GiDiagnostics[1],1);
    #endif
}
void ReportShadowRay() {
    #ifdef GI_DIAGNOSTICS
    InterlockedAdd(GiDiagnostics[2],1);
    #endif
}
float4 UnpackGiTexel(uint value) { return float4(value&255,(value>>8)&255,(value>>16)&255,value>>24)/255.0; }
int GiCoordinate(int value,int size,bool wrap) { return wrap?((value%size)+size)%size:clamp(value,0,size-1); }
float4 GiReadTexel(uint4 texture,int2 p,bool wrap) {
    p=int2(GiCoordinate(p.x,(int)texture.y,wrap),GiCoordinate(p.y,(int)texture.z,wrap));
    return UnpackGiTexel(GiTexels[texture.x+p.y*texture.y+p.x]);
}
float4 SampleTexture(uint4 texture,float2 uv,uint sampling) {
    bool wrap=sampling==2||sampling==3;
    if(wrap) uv=frac(uv); else uv=saturate(uv);
    if(sampling==0||sampling==2) return GiReadTexel(texture,(int2)floor(uv*texture.yz),wrap);
    float2 coordinate=uv*texture.yz-.5; int2 p=(int2)floor(coordinate); float2 f=frac(coordinate);
    return lerp(lerp(GiReadTexel(texture,p,wrap),GiReadTexel(texture,p+int2(1,0),wrap),f.x),
        lerp(GiReadTexel(texture,p+int2(0,1),wrap),GiReadTexel(texture,p+int2(1,1),wrap),f.x),f.y);
}
float3 GiWeights(float2 bary) { return float3(1-bary.x-bary.y,bary.x,bary.y); }
float2 GiDiffuseUv(GiTriangle tri,float2 bary) {
    float3 w=GiWeights(bary); return float2(dot(w,float3(tri.N0U0.w,tri.N1U1.w,tri.N2U2.w)),dot(w,tri.V012.xyz));
}
float2 GiSphereUv(GiTriangle tri,float2 bary) {
    float3 w=GiWeights(bary);
    if(tri.Meta.z==1) {
        float3 n0=tri.SphereUv01.xyz,n1=float3(tri.SphereUv01.w,tri.SphereUv2.xy),n2=float3(tri.SphereUv2.zw,tri.V012.w);
        float2 a=mul(float4(n0,0),GiCamera).xy,b=mul(float4(n1,0),GiCamera).xy,c=mul(float4(n2,0),GiCamera).xy;
        float2 projection=a*w.x+b*w.y+c*w.z;
        return float2(.5*projection.x+.5,-.5*projection.y+.5);
    }
    return tri.SphereUv01.xy*w.x+tri.SphereUv01.zw*w.y+tri.SphereUv2.xy*w.z;
}
float3 GetAlbedo(uint triangleIndex,float2 bary) {
    GiTriangle tri=GiTriangles[triangleIndex]; GiMaterial material=GiMaterials[tri.Meta.x];
    return saturate(material.DiffuseFactor.rgb*SampleTexture(material.DiffuseTexture,GiDiffuseUv(tri,bary),material.DiffuseTexture.w).rgb);
}
bool AcceptCandidate(uint triangleIndex,float2 bary,float3 rayDirection) {
    GiTriangle tri=GiTriangles[triangleIndex]; GiMaterial material=GiMaterials[tri.Meta.x];
    if(material.Parameters.z==0) return false;
    bool front=dot(cross(tri.P1.xyz-tri.P0.xyz,tri.P2.xyz-tri.P0.xyz),rayDirection)<0;
    if(material.Parameters.y==0&&!front) return false;
    float2 uv=GiDiffuseUv(tri,bary);
    uint cutoffBits=asuint(material.Parameters.x);
    float alpha;
    if((material.Flags.x==1u||material.Flags.x==2u) && cutoffBits>=0x00800000u && cutoffBits<0x7f800000u && all(isfinite(uv))) {
        // Equal decoded texel alphas survive the nested lerps unchanged. Keep the original decoder and multiply.
        float constantAlpha=UnpackGiTexel(GiTexels[material.DiffuseTexture.x]).a;
        alpha=min(material.DiffuseFactor.a,1)*constantAlpha;
    } else {
        alpha=min(material.DiffuseFactor.a,1)*SampleTexture(material.DiffuseTexture,uv,material.DiffuseTexture.w).a;
    }
    if(material.SphereTexture.w!=0) alpha*=SampleTexture(material.SphereTexture,GiSphereUv(tri,bary),material.DiffuseTexture.w).a;
    return alpha>=material.Parameters.x;
}
float3 GiGeometricNormal(GiTriangle tri) { return normalize(cross(tri.P1.xyz-tri.P0.xyz,tri.P2.xyz-tri.P0.xyz)); }
float3 GiShadingNormal(GiTriangle tri,float2 bary,float3 incoming) {
    float3 w=GiWeights(bary); float3 n=normalize(tri.N0U0.xyz*w.x+tri.N1U1.xyz*w.y+tri.N2U2.xyz*w.z);
    if(dot(n,incoming)>0) n=-n; return n;
}
uint GiHash(uint value) { value^=value>>16; value*=0x7feb352d; value^=value>>15; value*=0x846ca68b; return value^(value>>16); }
float GiRandom(uint value) { return (GiHash(value)>>8)*(1.0/16777216.0); }
float3 GiCosineDirection(float3 n,uint seed) {
    float u=GiRandom(seed),phi=6.28318530718*GiRandom(seed^0x9e3779b9);
    float3 tangent=normalize(cross(abs(n.z)<.999?float3(0,0,1):float3(0,1,0),n));
    return tangent*(sqrt(u)*cos(phi))+cross(n,tangent)*(sqrt(u)*sin(phi))+n*sqrt(1-u);
}
float2 GiBarycentricPosition(GiTriangle tri,float3 p) {
    float3 a=tri.P1.xyz-tri.P0.xyz,b=tri.P2.xyz-tri.P0.xyz,c=p-tri.P0.xyz;
    float aa=dot(a,a),ab=dot(a,b),bb=dot(b,b),ca=dot(c,a),cb=dot(c,b),d=aa*bb-ab*ab;
    return float2((bb*ca-ab*cb)/d,(aa*cb-ab*ca)/d);
}
float3 GiOffset(float3 p,float3 geometric,float3 direction) { return p+geometric*(dot(geometric,direction)>=0?GiTuning.x:-GiTuning.x); }