// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#include "Common.hlsli"
#include "TransparencyOitCommon.hlsli"

FullscreenVSOut VSFullScreen(uint vertexId : SV_VertexID)
{
    return FullscreenVSMain(vertexId);
}

[numthreads(8, 8, 1)]
void CSOitClear(uint3 dispatchId : SV_DispatchThreadID)
{
    uint2 tilePixel = dispatchId.xy;
    if (all(tilePixel == 0u))
        g_RwRawBuf[0].Store(MDA_OIT_COUNTER, 0u);

    if (any(tilePixel >= g_RootU0.zw))
        return;

    for (uint sampleIndex = 0u; sampleIndex < g_RootU1.x; ++sampleIndex)
        g_RwRawBuf[0].Store(MdaV2OitHeadAddress(tilePixel, sampleIndex), MDA_OIT_END);
}

uint MdaV2OitNext(uint node)
{
    return g_RwRawBuf[0].Load(MdaV2OitNodeAddress(node) + MDA_OIT_NODE_NEXT);
}

void MdaV2OitSetNext(uint node, uint next)
{
    g_RwRawBuf[0].Store(MdaV2OitNodeAddress(node) + MDA_OIT_NODE_NEXT, next);
}

bool MdaV2OitPrecedes(uint left, uint right)
{
    uint2 leftKey = g_RwRawBuf[0].Load2(MdaV2OitNodeAddress(left));
    uint2 rightKey = g_RwRawBuf[0].Load2(MdaV2OitNodeAddress(right));
    float leftDepth = asfloat(leftKey.x);
    float rightDepth = asfloat(rightKey.x);
    return leftDepth < rightDepth || (leftDepth == rightDepth && leftKey.y <= rightKey.y);
}

// Bottom-up merge sort: each pixel/sample owns its chain and only relinks its own nodes.
// Adjacent sorted runs double in length per pass, without allocating per-pixel scratch.
uint MdaV2OitSort(uint head)
{
    uint runSize = 1u;
    while (true)
    {
        uint inputHead = head;
        uint sortedHead = MDA_OIT_END;
        uint tail = MDA_OIT_END;
        uint mergeCount = 0u;

        while (inputHead != MDA_OIT_END)
        {
            ++mergeCount;
            uint left = inputHead;
            uint right = left;
            uint leftCount = 0u;
            while (leftCount < runSize && right != MDA_OIT_END)
            {
                right = MdaV2OitNext(right);
                ++leftCount;
            }

            uint rightCount = runSize;
            while (leftCount != 0u || (rightCount != 0u && right != MDA_OIT_END))
            {
                bool takeLeft = rightCount == 0u || right == MDA_OIT_END;
                if (leftCount == 0u)
                    takeLeft = false;
                else if (!takeLeft)
                    takeLeft = MdaV2OitPrecedes(left, right);

                uint node = takeLeft ? left : right;
                uint next = MdaV2OitNext(node);
                if (takeLeft)
                {
                    left = next;
                    --leftCount;
                }
                else
                {
                    right = next;
                    --rightCount;
                }

                if (tail == MDA_OIT_END)
                    sortedHead = node;
                else
                    MdaV2OitSetNext(tail, node);
                tail = node;
            }

            inputHead = right;
        }

        MdaV2OitSetNext(tail, MDA_OIT_END);
        if (mergeCount == 1u)
            return sortedHead;

        head = sortedHead;
        runSize *= 2u;
    }
}

void MdaV2OitComposite(uint headAddress)
{
    uint node = g_RwRawBuf[0].Load(headAddress);
    if (node == MDA_OIT_END)
        return;
    if (MdaV2OitNext(node) != MDA_OIT_END)
        node = MdaV2OitSort(node);
    uint resolvedNode = node;

    // Reverse-Z ascending is far to near. Store premultiplied RGBA in the first
    // node's color, now that the linked list will no longer be traversed.
    float4 accum = 0.0;
    while (node != MDA_OIT_END)
    {
        float4 color = asfloat(g_RwRawBuf[0].Load4(MdaV2OitNodeAddress(node) + MDA_OIT_NODE_COLOR));
        accum = float4(color.rgb * color.a, color.a) + accum * (1.0 - color.a);
        node = MdaV2OitNext(node);
    }
    g_RwRawBuf[0].Store4(MdaV2OitNodeAddress(resolvedNode) + MDA_OIT_NODE_COLOR, asuint(accum));
    g_RwRawBuf[0].Store(headAddress, resolvedNode);
}

[numthreads(8, 8, 1)]
void CSOitComposite(uint3 dispatchId : SV_DispatchThreadID)
{
    uint2 tilePixel = dispatchId.xy;
    if (any(tilePixel >= g_RootU0.zw))
        return;
    for (uint sampleIndex = 0u; sampleIndex < g_RootU1.x; ++sampleIndex)
        MdaV2OitComposite(MdaV2OitHeadAddress(tilePixel, sampleIndex));
}

float4 PSOitResolve(float4 position : SV_Position
#ifdef MDA_V2_OIT_MSAA
    , uint sampleIndex : SV_SampleIndex
#endif
) : SV_Target0
{
#ifndef MDA_V2_OIT_MSAA
    uint sampleIndex = 0u;
#endif
    uint2 tilePixel = uint2(position.xy) - g_RootU0.xy;
    if (any(tilePixel >= g_RootU0.zw) || sampleIndex >= g_RootU1.x)
        return 0.0;

    ByteAddressBuffer lists = g_RawBuf[g_RootU1.w];
    uint node = lists.Load(MdaV2OitHeadAddress(tilePixel, sampleIndex));
    if (node == MDA_OIT_END)
        return 0.0;
    return asfloat(lists.Load4(MdaV2OitNodeAddress(node) + MDA_OIT_NODE_COLOR));
}
