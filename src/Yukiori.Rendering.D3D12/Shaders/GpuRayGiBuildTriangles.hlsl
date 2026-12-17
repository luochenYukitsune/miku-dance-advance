// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer RayGiBuildConstants : register(b0) {
    uint TriangleCount;
    uint HasWorld;
    uint Pad0;
    uint Pad1;
    float4 WorldR0;
    float4 WorldR1;
    float4 WorldR2;
    float4 WorldR3;
    float4 NormalWorldR0;
    float4 NormalWorldR1;
    float4 NormalWorldR2;
    float4 NormalWorldR3;
};

ByteAddressBuffer SkinnedVertices : register(t0);
ByteAddressBuffer Indices : register(t1);
ByteAddressBuffer TriangleMaterials : register(t2);
RWByteAddressBuffer OutTriangles : register(u0);
RWByteAddressBuffer OutBlasPositions : register(u1);

[numthreads(256, 1, 1)]
void CSBuildRayGiTriangles(uint3 dispatchId : SV_DispatchThreadID) {
    uint tid = dispatchId.x;
    if (tid >= TriangleCount) return;

    uint3 idx = Indices.Load3(tid * 12u);
    uint aAddr = idx.x * 32u;
    uint bAddr = idx.y * 32u;
    uint cAddr = idx.z * 32u;

    uint4 a0 = SkinnedVertices.Load4(aAddr); uint4 a1 = SkinnedVertices.Load4(aAddr + 16u);
    uint4 b0 = SkinnedVertices.Load4(bAddr); uint4 b1 = SkinnedVertices.Load4(bAddr + 16u);
    uint4 c0 = SkinnedVertices.Load4(cAddr); uint4 c1 = SkinnedVertices.Load4(cAddr + 16u);

    float3 pa = asfloat(a0.xyz); float3 na = float3(asfloat(a0.w), asfloat(a1.x), asfloat(a1.y)); float2 uva = asfloat(a1.zw);
    float3 pb = asfloat(b0.xyz); float3 nb = float3(asfloat(b0.w), asfloat(b1.x), asfloat(b1.y)); float2 uvb = asfloat(b1.zw);
    float3 pc = asfloat(c0.xyz); float3 nc = float3(asfloat(c0.w), asfloat(c1.x), asfloat(c1.y)); float2 uvc = asfloat(c1.zw);

    float3 wp0 = pa, wp1 = pb, wp2 = pc;
    float3 wn0 = na, wn1 = nb, wn2 = nc;
    if (HasWorld != 0u) {
        wp0 = pa.x * WorldR0.xyz + pa.y * WorldR1.xyz + pa.z * WorldR2.xyz + WorldR3.xyz;
        wp1 = pb.x * WorldR0.xyz + pb.y * WorldR1.xyz + pb.z * WorldR2.xyz + WorldR3.xyz;
        wp2 = pc.x * WorldR0.xyz + pc.y * WorldR1.xyz + pc.z * WorldR2.xyz + WorldR3.xyz;
        wn0 = na.x * NormalWorldR0.xyz + na.y * NormalWorldR1.xyz + na.z * NormalWorldR2.xyz;
        wn1 = nb.x * NormalWorldR0.xyz + nb.y * NormalWorldR1.xyz + nb.z * NormalWorldR2.xyz;
        wn2 = nc.x * NormalWorldR0.xyz + nc.y * NormalWorldR1.xyz + nc.z * NormalWorldR2.xyz;
    }

    uint matIdx = TriangleMaterials.Load(tid * 4u);
    uint tAddr = tid * 160u;
    OutTriangles.Store4(tAddr, uint4(asuint(wp0), 0u));
    OutTriangles.Store4(tAddr + 16u, uint4(asuint(wp1), 0u));
    OutTriangles.Store4(tAddr + 32u, uint4(asuint(wp2), 0u));
    OutTriangles.Store4(tAddr + 48u, uint4(asuint(wn0), asuint(uva.x)));
    OutTriangles.Store4(tAddr + 64u, uint4(asuint(wn1), asuint(uvb.x)));
    OutTriangles.Store4(tAddr + 80u, uint4(asuint(wn2), asuint(uvc.x)));
    OutTriangles.Store4(tAddr + 96u, asuint(float4(uva.y, uvb.y, uvc.y, nc.z)));
    OutTriangles.Store4(tAddr + 112u, uint4(asuint(na), asuint(nb.x)));
    OutTriangles.Store4(tAddr + 128u, uint4(asuint(nb.y), asuint(nb.z), asuint(nc.x), asuint(nc.y)));
    OutTriangles.Store4(tAddr + 144u, uint4(matIdx, tid, 1u, 0u));

    uint pAddr = tid * 36u;
    OutBlasPositions.Store3(pAddr, asuint(wp0));
    OutBlasPositions.Store3(pAddr + 12u, asuint(wp1));
    OutBlasPositions.Store3(pAddr + 24u, asuint(wp2));
}