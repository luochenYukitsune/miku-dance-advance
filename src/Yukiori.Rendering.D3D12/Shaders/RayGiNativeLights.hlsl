// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

struct GiNativeLight { float4 PositionKind; float4 DirectionRange; float4 ColorIntensity; float4 ConeShadow; float4 AreaRightTile; };
StructuredBuffer<GiNativeLight> GiNativeLights:register(t9);
NATIVE_LIGHT_MODEL
float3 GiNativeOutgoing(uint triangleIndex,float2 bary,float3 q,float3 normal) {
    float3 incident=0;
    if(GiReserved.z>0) incident=GiReserved.z.xxx;
    uint receiverMask=0xffffffffu;
    if(GiReserved.y>0) receiverMask=asuint(GiNativeLights[(uint)GiReserved.x+GiTriangles[triangleIndex].Meta.x].PositionKind.x);
    [loop] for(uint i=0;i<(uint)GiReserved.x;i++) {
        if((receiverMask & (1u<<i))==0) continue;
        GiNativeLight source=GiNativeLights[i];
        [loop] for(uint sample=0;sample<(source.PositionKind.w==3?4u:1u);sample++) {
        GiNativeLight light=source;
        if(light.PositionKind.w==3) {
            float2 sign=float2((sample&1)?1:-1,(sample&2)?1:-1);
            float3 up=cross(light.AreaRightTile.xyz,light.DirectionRange.xyz);
            light.PositionKind.xyz+=(light.AreaRightTile.xyz*(sign.x*light.ConeShadow.x)+up*(sign.y*light.ConeShadow.y))*.5773502691896258;
            light.ColorIntensity.w*=.25;
        }
        float3 delta=light.PositionKind.xyz-q;
        float rawDistanceSquared=dot(delta,delta);
        if(light.PositionKind.w!=0 && rawDistanceSquared<1e-12) continue;
        float distanceSquared=max(rawDistanceSquared,.0001);
        float distance=sqrt(rawDistanceSquared);
        float3 toward=light.PositionKind.w==0?-light.DirectionRange.xyz:delta/distance;
        float attenuation=NativeLightAttenuation(light.PositionKind,light.DirectionRange,light.ConeShadow,distanceSquared,toward);
        float cosine=max(dot(normal,toward),0);
        if(cosine<=0 || attenuation<=0) continue;
        if(light.ConeShadow.z>0) {
            GiRay shadow;shadow.Origin=GiOffset(q,GiGeometricNormal(GiTriangles[triangleIndex]),toward);
            shadow.Direction=toward;shadow.TMin=GiTuning.x;
            shadow.TMax=light.PositionKind.w==0?GiLightDirectionDistance.w:max(distance-GiTuning.x,GiTuning.x);
            ReportShadowRay();
            if(TraceAny(shadow)) continue;
        }
        // Keep the bounded colour*intensity product before inverse-square amplification.
        // A tiny colour with huge intensity must not overflow an intensity*attenuation intermediate.
        precise float3 irradiance=light.ColorIntensity.rgb*light.ColorIntensity.w;
        precise float angularRadiance=attenuation*(cosine/3.14159265359);
        incident+=irradiance*angularRadiance;
        }
    }
    return GetAlbedo(triangleIndex,bary)*incident*GiTuning.y;
}