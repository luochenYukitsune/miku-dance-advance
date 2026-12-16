// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer OutlineExpandConstants : register(b0) {
    uint VertexCount;
    uint RangeCount;
    float ModelBase;
    uint WriteModern;
    uint WriteWidthSource;
    uint HasAdditionalUv;
    uint Pad0;
    uint Pad1;
};

ByteAddressBuffer SkinnedVertices : register(t0);
ByteAddressBuffer StaticOutline : register(t1);
ByteAddressBuffer DeferredRanges : register(t2);
ByteAddressBuffer MaterialWidths : register(t3);
ByteAddressBuffer AdditionalUvs : register(t4);

RWByteAddressBuffer OutExpanded : register(u0);
RWByteAddressBuffer OutWidthSource : register(u1);
RWByteAddressBuffer OutModernOutline : register(u2);

bool IsDeferred(uint index) {
    int lo = 0;
    int hi = (int)RangeCount - 1;
    while (lo <= hi) {
        int mid = (lo + hi) >> 1;
        uint2 bounds = DeferredRanges.Load2((uint)mid * 8u);
        if (index < bounds.x) hi = mid - 1;
        else if (index >= bounds.y) lo = mid + 1;
        else return true;
    }
    return false;
}

[numthreads(256, 1, 1)]
void CSExpandOutline(uint3 dispatchId : SV_DispatchThreadID) {
    uint tid = dispatchId.x;
    if (tid >= VertexCount) return;

    uint sAddr = tid * 36u;
    float3 pos = asfloat(StaticOutline.Load3(sAddr));
    float3 nrm = asfloat(StaticOutline.Load3(sAddr + 12u));
    int mode = asint(StaticOutline.Load(sAddr + 24u));
    float vScale = asfloat(StaticOutline.Load(sAddr + 28u));
    int matIdx = asint(StaticOutline.Load(sAddr + 32u));

    uint vAddr = tid * 32u;
    uint4 va = SkinnedVertices.Load4(vAddr);
    uint4 vb = SkinnedVertices.Load4(vAddr + 16u);
    float3 surfPos = asfloat(va.xyz);
    float3 surfNrm = float3(asfloat(va.w), asfloat(vb.x), asfloat(vb.y));
    float2 surfUv = asfloat(vb.zw);

    if (IsDeferred(tid)) {
        pos = surfPos;
        nrm = surfNrm;
    }

    float width = asfloat(MaterialWidths.Load((uint)matIdx * 4u));
    precise float3 expanded;
    if (mode == 1) {
        expanded = pos - nrm * 0.005f;
    } else {
        expanded = pos + (((nrm * ModelBase) * vScale) * width);
    }

    OutExpanded.Store4(tid * 16u, uint4(asuint(expanded), asuint(1.0f)));

    if (WriteWidthSource != 0u) {
        float expandFlag = mode == 0 ? 1.0f : 0.0f;
        OutWidthSource.Store4(tid * 16u, uint4(asuint(pos), asuint(expandFlag)));
    }

    if (WriteModern != 0u) {
        float2 uv1 = HasAdditionalUv != 0u ? asfloat(AdditionalUvs.Load2(tid * 64u)) : float2(0.0f, 0.0f);
        uint mAddr = tid * 52u;
        OutModernOutline.Store3(mAddr, asuint(expanded));
        OutModernOutline.Store3(mAddr + 12u, asuint(surfPos));
        OutModernOutline.Store3(mAddr + 24u, asuint(surfNrm));
        OutModernOutline.Store2(mAddr + 36u, asuint(surfUv));
        OutModernOutline.Store2(mAddr + 44u, asuint(uv1));
    }
}