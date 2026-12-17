// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer TemporalPackConstants : register(b0) {
    uint VertexCount;
    uint Mode;
    uint Pad0;
    uint Pad1;
};

ByteAddressBuffer CurrA : register(t0);
ByteAddressBuffer PrevA : register(t1);
ByteAddressBuffer AuxSurface : register(t2);
RWByteAddressBuffer Output : register(u0);

[numthreads(256, 1, 1)]
void CSPackTemporal(uint3 dispatchId : SV_DispatchThreadID) {
    uint tid = dispatchId.x;
    if (tid >= VertexCount) return;

    if (Mode == 0u) {
        // TemporalVertex: 24B (float3 Current, float3 Previous) from 32B surfaces.
        float3 currPos = asfloat(CurrA.Load3(tid * 32u));
        float3 prevPos = asfloat(PrevA.Load3(tid * 32u));
        uint outAddr = tid * 24u;
        Output.Store3(outAddr, asuint(currPos));
        Output.Store3(outAddr + 12u, asuint(prevPos));
        return;
    }
    if (Mode == 4u) {
        // SourcePair: 32B (float4 Current, float4 Previous) from 16B WidthSources.
        uint4 c = CurrA.Load4(tid * 16u);
        uint4 p = PrevA.Load4(tid * 16u);
        uint outAddr = tid * 32u;
        Output.Store4(outAddr, c);
        Output.Store4(outAddr + 16u, p);
        return;
    }

    // CharacterTemporalVertex: 56B (Current, Previous, Normal, Uv, SourcePosition)
    uint vAddr = tid * 32u;
    uint4 va = AuxSurface.Load4(vAddr);
    uint4 vb = AuxSurface.Load4(vAddr + 16u);
    float3 surfPos = asfloat(va.xyz);
    float3 surfNrm = float3(asfloat(va.w), asfloat(vb.x), asfloat(vb.y));
    float2 surfUv = asfloat(vb.zw);

    float3 cOut, pOut, oNrm;
    float2 oUv;
    if (Mode == 1u) {
        cOut = asfloat(CurrA.Load3(vAddr));
        pOut = asfloat(PrevA.Load3(vAddr));
        oNrm = surfNrm;
        oUv = surfUv;
    } else if (Mode == 2u) {
        cOut = asfloat(CurrA.Load3(tid * 16u));
        pOut = asfloat(PrevA.Load3(tid * 16u));
        oNrm = float3(0.0f, 0.0f, 0.0f);
        oUv = float2(0.0f, 0.0f);
    } else {
        cOut = asfloat(CurrA.Load3(tid * 16u));
        pOut = asfloat(PrevA.Load3(tid * 16u));
        oNrm = surfNrm;
        oUv = surfUv;
    }

    uint dst = tid * 56u;
    Output.Store3(dst, asuint(cOut));
    Output.Store3(dst + 12u, asuint(pOut));
    Output.Store3(dst + 24u, asuint(oNrm));
    Output.Store2(dst + 36u, asuint(oUv));
    Output.Store3(dst + 44u, asuint(surfPos));
}