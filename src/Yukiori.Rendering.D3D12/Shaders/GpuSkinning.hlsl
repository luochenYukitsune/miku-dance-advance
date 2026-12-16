// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

cbuffer SkinConstants : register(b0) {
    uint RangeStart;
    uint VertexCount;
    uint MorphCount;
    uint HasSdef;
    uint HasQdef;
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

ByteAddressBuffer RestVertices : register(t0);
ByteAddressBuffer Bindings : register(t1);
ByteAddressBuffer SdefBindings : register(t2);
ByteAddressBuffer SkinMatrices : register(t3);
ByteAddressBuffer SdefRotations : register(t4);
ByteAddressBuffer QdefReal : register(t5);
ByteAddressBuffer QdefDual : register(t6);
ByteAddressBuffer MorphIndices : register(t7);
ByteAddressBuffer MorphPositions : register(t8);
ByteAddressBuffer MorphUvs : register(t9);
RWByteAddressBuffer OutputVertices : register(u0);

float4 LoadFloat4(ByteAddressBuffer buf, int index) {
    return asfloat(buf.Load4((uint)index * 16u));
}

float3 TransformPointFromPalette(float3 p, ByteAddressBuffer matrices, int bone) {
    uint addr = (uint)bone * 64u;
    float4 r0 = asfloat(matrices.Load4(addr));
    float4 r1 = asfloat(matrices.Load4(addr + 16u));
    float4 r2 = asfloat(matrices.Load4(addr + 32u));
    float4 r3 = asfloat(matrices.Load4(addr + 48u));
    return p.x * r0.xyz + p.y * r1.xyz + p.z * r2.xyz + r3.xyz;
}

float3 TransformNormalFromPalette(float3 n, ByteAddressBuffer matrices, int bone) {
    uint addr = (uint)bone * 64u;
    float4 r0 = asfloat(matrices.Load4(addr));
    float4 r1 = asfloat(matrices.Load4(addr + 16u));
    float4 r2 = asfloat(matrices.Load4(addr + 32u));
    return n.x * r0.xyz + n.y * r1.xyz + n.z * r2.xyz;
}

float4 QuatMul(float4 a, float4 b) {
    return float4(
        a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
        a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
        a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
        a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z);
}

float3 QuatRotate(float3 v, float4 q) {
    float3 t = 2.0f * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

float4 QuatSlerp(float4 q1, float4 q2, float t) {
    float d = dot(q1, q2);
    if (d < 0.0f) {
        d = -d;
        q2 = -q2;
    }
    float s1, s2;
    if (d > 0.999995f) {
        s1 = 1.0f - t;
        s2 = t;
    } else {
        float omega = acos(clamp(d, 0.0f, 1.0f));
        float invSin = 1.0f / sin(omega);
        s1 = sin((1.0f - t) * omega) * invSin;
        s2 = sin(t * omega) * invSin;
    }
    float4 res = s1 * q1 + s2 * q2;
    float lenSq = dot(res, res);
    return lenSq > 0.0f ? res * (1.0f / sqrt(lenSq)) : float4(0.0f, 0.0f, 0.0f, 1.0f);
}

void AddBdefInfluence(int bone, float w, float3 vPos, float3 vNorm, inout float3 pos, inout float3 normal) {
    if (w == 0.0f) return;
    pos += TransformPointFromPalette(vPos, SkinMatrices, bone) * w;
    normal += TransformNormalFromPalette(vNorm, SkinMatrices, bone) * w;
}

[numthreads(256, 1, 1)]
void CSSkinVertices(uint3 dispatchId : SV_DispatchThreadID) {
    uint tid = dispatchId.x;
    if (tid >= VertexCount) return;

    uint vAddr = tid * 32u;
    uint4 va = RestVertices.Load4(vAddr);
    uint4 vb = RestVertices.Load4(vAddr + 16u);
    float3 vPos = asfloat(va.xyz);
    float3 restNormal = float3(asfloat(va.w), asfloat(vb.x), asfloat(vb.y));
    float2 vUv = asfloat(vb.zw);

    if (MorphCount > 0u) {
        int lo = 0;
        int hi = (int)MorphCount - 1;
        while (lo <= hi) {
            int mid = (lo + hi) >> 1;
            int idx = asint(MorphIndices.Load((uint)mid * 4u));
            if (idx == (int)tid) {
                vPos += asfloat(MorphPositions.Load3((uint)mid * 12u));
                vUv += asfloat(MorphUvs.Load2((uint)mid * 8u));
                break;
            }
            if (idx < (int)tid) lo = mid + 1;
            else hi = mid - 1;
        }
    }

    uint bAddr = tid * 36u;
    int4 bHead = asint(Bindings.Load4(bAddr));
    int kind = bHead.x;
    int b0 = bHead.y;
    int b1 = bHead.z;
    int b2 = bHead.w;
    int b3 = asint(Bindings.Load(bAddr + 16u));
    float4 weights = asfloat(Bindings.Load4(bAddr + 20u));

    float3 pos = float3(0.0f, 0.0f, 0.0f);
    float3 normal = float3(0.0f, 0.0f, 0.0f);

    if (kind == 4) {
        float4 refQ = float4(0.0f, 0.0f, 0.0f, 0.0f);
        float4 blendedReal = float4(0.0f, 0.0f, 0.0f, 0.0f);
        float4 blendedDual = float4(0.0f, 0.0f, 0.0f, 0.0f);
        bool hasRef = false;
        int bonesArr[4] = { b0, b1, b2, b3 };
        float weightsArr[4] = { weights.x, weights.y, weights.z, weights.w };
        [unroll]
        for (uint slot = 0u; slot < 4u; slot++) {
            float w = weightsArr[slot];
            if (w == 0.0f) continue;
            int bone = bonesArr[slot];
            float4 qr = LoadFloat4(QdefReal, bone);
            float4 qd = LoadFloat4(QdefDual, bone);
            if (!hasRef) { refQ = qr; hasRef = true; }
            if (dot(refQ, qr) < 0.0f) w = -w;
            blendedReal += qr * w;
            blendedDual += qd * w;
        }
        float normSq = dot(blendedReal, blendedReal);
        float invNorm = normSq > 1e-12f ? (1.0f / sqrt(normSq)) : 1.0f;
        blendedReal *= invNorm;
        blendedDual *= invNorm;
        blendedDual -= blendedReal * dot(blendedReal, blendedDual);
        float4 transQ = QuatMul(blendedDual, float4(-blendedReal.xyz, blendedReal.w)) * 2.0f;
        pos = QuatRotate(vPos, blendedReal) + transQ.xyz;
        normal = QuatRotate(restNormal, blendedReal);
    } else if (kind == 3) {
        int bone0 = weights.x > 0.0f ? b0 : b1;
        int bone1 = weights.y > 0.0f ? b1 : b0;
        float4 rot = QuatSlerp(LoadFloat4(SdefRotations, bone0), LoadFloat4(SdefRotations, bone1), weights.y);
        uint sAddr = tid * 36u;
        float3 sdefC = asfloat(SdefBindings.Load3(sAddr));
        float3 anchor0 = asfloat(SdefBindings.Load3(sAddr + 12u));
        float3 anchor1 = asfloat(SdefBindings.Load3(sAddr + 24u));
        float3 offset = TransformPointFromPalette(anchor0, SkinMatrices, bone0) * weights.x
            + TransformPointFromPalette(anchor1, SkinMatrices, bone1) * weights.y;
        pos = QuatRotate(vPos - sdefC, rot) + offset;
        normal = QuatRotate(restNormal, rot);
    } else {
        AddBdefInfluence(b0, weights.x, vPos, restNormal, pos, normal);
        if (kind != 0) AddBdefInfluence(b1, weights.y, vPos, restNormal, pos, normal);
        if (kind == 2) {
            AddBdefInfluence(b2, weights.z, vPos, restNormal, pos, normal);
            AddBdefInfluence(b3, weights.w, vPos, restNormal, pos, normal);
        }
    }

    float nLenSq = dot(normal, normal);
    if (nLenSq > 1e-12f) {
        normal *= (1.0f / sqrt(nLenSq));
    } else {
        float rLenSq = dot(restNormal, restNormal);
        normal = rLenSq > 1e-12f ? restNormal * (1.0f / sqrt(rLenSq)) : float3(0.0f, 0.0f, 0.0f);
    }

    if (HasWorld != 0u) {
        pos = pos.x * WorldR0.xyz + pos.y * WorldR1.xyz + pos.z * WorldR2.xyz + WorldR3.xyz;
        normal = normal.x * NormalWorldR0.xyz + normal.y * NormalWorldR1.xyz + normal.z * NormalWorldR2.xyz;
        float wnLenSq = dot(normal, normal);
        normal = wnLenSq > 1e-12f ? normal * (1.0f / sqrt(wnLenSq)) : float3(0.0f, 0.0f, 0.0f);
    }

    uint outAddr = (RangeStart + tid) * 32u;
    OutputVertices.Store4(outAddr, uint4(asuint(pos), asuint(normal.x)));
    OutputVertices.Store4(outAddr + 16u, uint4(asuint(normal.y), asuint(normal.z), asuint(vUv)));
}