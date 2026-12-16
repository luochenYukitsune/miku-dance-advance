// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

[numthreads(8,8,1)] void CSMain(uint3 thread:SV_DispatchThreadID) {
    if(any(thread.xy>=GiDispatch.xy)) return;
    float4 receiver=GiGBufferNormal.Load(int3(thread.xy,0));
    uint pixelIndex=thread.y*GiDispatch.x+thread.x;
    if(receiver.w<1) { GiIndirect[pixelIndex]=0; return; }
    uint receiverIndex=(uint)receiver.w-1;
    GiTriangle tri=GiTriangles[receiverIndex]; float3 p=GiGBufferPosition.Load(int3(thread.xy,0)).xyz;
    float3 n=normalize(receiver.xyz),geometric=GiGeometricNormal(tri);
    #ifdef GI_TOON
    float3 sum=0;
    #else
    float3 albedo=GetAlbedo(receiverIndex,GiBarycentricPosition(tri,p)),sum=0;
    #endif
    uint nearHits=0;
    for(uint sampleIndex=0;sampleIndex<GiDispatch.z;sampleIndex++) {
        uint seed=GiHash(thread.x+GiDispatch.x*thread.y)^GiHash(GiDispatch.w)^GiHash(sampleIndex+0x12345);
        float3 direction=GiCosineDirection(n,seed);
        GiRay ray; ray.Origin=GiOffset(p,geometric,direction);ray.TMin=GiTuning.x;ray.Direction=direction;ray.TMax=GiLightDirectionDistance.w;
        GiHit hit;
        if(TraceClosest(ray,hit)) {
            if(hit.T<=GiTuning.z) nearHits++;
            ReportSecondaryHit();
            GiTriangle secondary=GiTriangles[hit.TriangleIndex]; GiMaterial material=GiMaterials[secondary.Meta.x];
            float3 q=ray.Origin+ray.Direction*hit.T,normal=GiShadingNormal(secondary,hit.Barycentrics,ray.Direction);
            float3 light=normalize(GiLightDirectionDistance.xyz),outgoing=material.Emission.rgb;
            float cosine=max(dot(normal,light),0);
            if(cosine>0) {
                GiRay shadow;shadow.Origin=GiOffset(q,GiGeometricNormal(secondary),light);shadow.TMin=GiTuning.x;shadow.Direction=light;shadow.TMax=GiLightDirectionDistance.w;
                ReportShadowRay();
                if(!TraceAny(shadow)) outgoing+=GetAlbedo(hit.TriangleIndex,hit.Barycentrics)*(GiIrradianceStrength.xyz*(cosine/3.14159265359))*GiTuning.y;
            }
            #ifdef GI_TOON
            sum+=outgoing;
            #else
            sum+=albedo*outgoing;
            #endif
        }
        #ifdef GI_SKY_ENV
        else if(GiMaterialAllowsSky(tri.Meta.x)) {
            float3 skyInc=GiSampleSky(direction);
            #ifdef GI_TOON
            sum+=skyInc;
            #else
            sum+=albedo*skyInc;
            #endif
        }
        #endif
    }
    GiIndirect[pixelIndex]=float4(sum/GiDispatch.z,1-(float)nearHits/GiDispatch.z);
}